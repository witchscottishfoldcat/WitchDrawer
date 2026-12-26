using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Services;

internal sealed class FileRestoreService(
    BoxRepository boxesRepo,
    ItemRepository itemsRepo,
    FileJournalRepository journalRepo,
    BoxStoragePathResolver _storage,
    FileOperationCoordinator _operations,
    BoxChangeNotifier Changes)
{
    public Task<ItemDeleteResult> DeleteItemAsync(Guid itemId, CancellationToken cancellationToken = default)
        => _operations.RunExclusiveAsync(() => DeleteItemCoreAsync(itemId, null, cancellationToken), cancellationToken);

    public Task<ItemDeleteResult> DeleteItemFromBoxAsync(Guid boxId, Guid itemId, CancellationToken cancellationToken = default)
        => _operations.RunExclusiveAsync(() => DeleteItemCoreAsync(itemId, boxId, cancellationToken), cancellationToken);

    private async Task<ItemDeleteResult> DeleteItemCoreAsync(Guid itemId, Guid? expectedBoxId, CancellationToken cancellationToken)
    {
        var item = await itemsRepo.GetItemAsync(itemId, cancellationToken)
            ?? throw new InvalidOperationException("Item does not exist.");
        if (expectedBoxId is Guid boxId && item.BoxId != boxId)
            throw new InvalidOperationException(Strings.Get("TheFileMovedToAnotherBoxRefreshAndTry"));

        if (string.IsNullOrWhiteSpace(item.StoredPath))
        {
            await itemsRepo.RemoveItemAsync(itemId, cancellationToken);
            Changes.Publish(item.BoxId);
            return ItemDeleteResult.ReferenceRemoved(item.Id, item.DisplayName);
        }

        await _operations.EnsureSingleOwnerAsync(item, cancellationToken);
        return await RestoreAndRemoveStoredItemAsync(item, reservedTargets: null, cancellationToken);
    }

    public Task<BoxDeleteResult> DeleteBoxAsync(Guid boxId, CancellationToken cancellationToken = default)
        => _operations.RunExclusiveAsync(() => DeleteBoxCoreAsync(boxId, cancellationToken), cancellationToken);

    private async Task<BoxDeleteResult> DeleteBoxCoreAsync(Guid boxId, CancellationToken cancellationToken)
    {
        var box = await boxesRepo.GetBoxAsync(boxId, cancellationToken)
            ?? throw new InvalidOperationException("Box does not exist.");

        if (box.Type is BoxType.Mapping or BoxType.Todo)
        {
            await boxesRepo.RemoveBoxAsync(boxId, cancellationToken);
            Changes.Publish(boxId);
            return new BoxDeleteResult(
                box.Id,
                box.Name,
                box.Type,
                BoxRemoved: true,
                RestoredCount: 0,
                FailedCount: 0,
                Failures: Array.Empty<string>());
        }

        // Restoring takes several short database steps per file.
        await using var idleConnection = await journalRepo.OpenIdleConnectionAsync(cancellationToken);
        var items = await itemsRepo.GetItemsAsync(boxId, cancellationToken);
        var itemIds = items.Select(item => item.Id).ToHashSet();
        var pending = await journalRepo.GetPendingFileOperationsAsync(cancellationToken);
        if (pending.Any(operation => operation.ResultItem?.BoxId == boxId || itemIds.Contains(operation.ItemId)))
        {
            throw new InvalidOperationException(Strings.Get("TheBoxHasPendingFileRecoveryOperationsCompleteRecovery"));
        }
        // Check the snapshot once before moving anything, not once per item.
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item.StoredPath) && !sources.Add(PathSafety.GetComparisonPath(item.StoredPath)))
                throw new InvalidOperationException(Strings.Get("DuplicateStoredPath"));
        }
        var reservedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restoredCount = 0;
        var missingCount = 0;
        var failures = new List<string>();

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.StoredPath))
            {
                await itemsRepo.RemoveItemAsync(item.Id, cancellationToken);
                Changes.Publish(boxId);
                continue;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await RestoreAndRemoveStoredItemAsync(item, reservedTargets, cancellationToken);
                if (result.RemovedMissingRecord) missingCount++;
                else restoredCount++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                failures.Add($"{item.DisplayName}: {exception.Message}");
            }
        }

        if (failures.Count > 0)
        {
            return new BoxDeleteResult(
                box.Id,
                box.Name,
                box.Type,
                BoxRemoved: false,
                RestoredCount: restoredCount,
                FailedCount: failures.Count,
                Failures: failures,
                MissingCount: missingCount);
        }

        await boxesRepo.RemoveBoxAsync(boxId, cancellationToken);
        Changes.Publish(boxId);
        var (leftoverCount, leftoverDirectory) = CleanUpBoxStorageDirectory(box);

        return new BoxDeleteResult(
            box.Id,
            box.Name,
            box.Type,
            BoxRemoved: true,
            RestoredCount: restoredCount,
            FailedCount: 0,
            Failures: Array.Empty<string>(),
            MissingCount: missingCount,
            LeftoverCount: leftoverCount,
            LeftoverDirectory: leftoverDirectory);
    }

    private async Task<ItemDeleteResult> RestoreAndRemoveStoredItemAsync(
        DrawerItem item,
        HashSet<string>? reservedTargets,
        CancellationToken cancellationToken)
    {
        // Check and remove missing records under the same gate as file moves. A queued
        // deletion must not erase a row that another operation has moved elsewhere.
        var currentItem = await itemsRepo.GetItemAsync(item.Id, cancellationToken);
        if (currentItem is null || !PathSafety.PathsEqual(currentItem.StoredPath, item.StoredPath))
        {
            throw new InvalidOperationException(Strings.Get("TheFileWasMovedOrRemovedByAnotherOperation"));
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (IsStoredPathConfirmedMissing(item.BoxId, item.StoredPath!))
        {
            if (!await journalRepo.RemoveMissingItemUnlessPendingAsync(item.Id, item.StoredPath!, cancellationToken))
            {
                throw new InvalidOperationException(Strings.Get("TheFileHasAPendingOperationOrItsRecord"));
            }
            Changes.Publish(item.BoxId);
            return ItemDeleteResult.MissingRecordRemoved(item.Id, item.DisplayName);
        }

        var plan = CreateRestorePlan(item, reservedTargets);
        var operation = new PendingFileOperation(
            Guid.NewGuid(), PendingFileOperationKind.Remove, item.Id,
            plan.SourcePath, plan.TargetPath, plan.IsDirectory, null);
        var completed = await _operations.ExecuteJournaledOperationAsync(operation, cancellationToken,
            onCommitted: () => Changes.Publish(item.BoxId));
        return new ItemDeleteResult(
            item.Id,
            item.DisplayName,
            WasStoredItem: true,
            RestoredPath: completed.TargetPath,
            RestoredToOriginal: plan.RestoredToOriginal,
            RestoredToDesktop: plan.RestoredToDesktop);
    }

    private bool IsStoredPathConfirmedMissing(Guid boxId, string storedPath)
    {
        var fullPath = Path.GetFullPath(storedPath);
        _storage.ValidateItem(boxId, fullPath);
        try
        {
            File.GetAttributes(fullPath);
            return false;
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }

        // Exists also returns false for inaccessible paths. Require a readable parent
        // directory and confirm the entry is absent; offline storage and access errors
        // must preserve the original location and any pending recovery information.
        var parent = Path.GetDirectoryName(fullPath)!;
        return !Directory.EnumerateFileSystemEntries(parent).Any(entry =>
            PathSafety.PathsEqual(entry, fullPath));
    }

    private RestorePlan CreateRestorePlan(DrawerItem item, HashSet<string>? reservedTargets)
    {
        if (string.IsNullOrWhiteSpace(item.StoredPath))
        {
            throw new InvalidOperationException("Mapping items do not have stored files to restore.");
        }

        var storedPath = PathSafety.GetFullExistingPath(item.StoredPath);
        _storage.ValidateItem(item.BoxId, storedPath);

        var isDirectory = Directory.Exists(storedPath);
        var originalName = ResolveRestoreFileName(item, storedPath);

        if (TryGetExistingOriginalDirectory(item.SourcePath, out var originalDirectory))
        {
            var targetPath = FileNameService.GetUniqueDestinationPath(originalDirectory, originalName, isDirectory, reservedTargets);
            PathSafety.EnsureChildPath(originalDirectory, targetPath);
            return new RestorePlan(storedPath, targetPath, isDirectory, RestoredToOriginal: true, RestoredToDesktop: false);
        }

        var desktopDirectory = GetDesktopDirectory();
        Directory.CreateDirectory(desktopDirectory);
        var desktopTarget = FileNameService.GetUniqueDestinationPath(desktopDirectory, originalName, isDirectory, reservedTargets);
        PathSafety.EnsureChildPath(desktopDirectory, desktopTarget);
        return new RestorePlan(storedPath, desktopTarget, isDirectory, RestoredToOriginal: false, RestoredToDesktop: true);
    }

    private static string ResolveRestoreFileName(DrawerItem item, string storedPath)
    {
        if (!string.IsNullOrWhiteSpace(item.SourcePath))
        {
            try
            {
                var originalPath = Path.GetFullPath(item.SourcePath);
                var fromSource = Path.GetFileName(originalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(fromSource))
                {
                    return fromSource;
                }
            }
            catch
            {
                // Fall through to display name / stored path.
            }
        }

        if (!string.IsNullOrWhiteSpace(item.DisplayName))
        {
            return item.DisplayName;
        }

        var fromStored = Path.GetFileName(storedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(fromStored))
        {
            throw new InvalidOperationException("Item does not contain a file name to restore.");
        }

        return fromStored;
    }

    private static bool TryGetExistingOriginalDirectory(string? sourcePath, out string directory)
    {
        directory = string.Empty;
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return false;
        }

        try
        {
            var originalPath = Path.GetFullPath(sourcePath);
            var originalDirectory = Path.GetDirectoryName(originalPath);
            if (string.IsNullOrWhiteSpace(originalDirectory) || !Directory.Exists(originalDirectory))
            {
                return false;
            }

            directory = originalDirectory;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string GetDesktopDirectory()
    {
        var desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktopPath))
        {
            desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (string.IsNullOrWhiteSpace(desktopPath))
        {
            throw new InvalidOperationException("Desktop directory is not available for restore fallback.");
        }

        return Path.GetFullPath(desktopPath);
    }

    private (int LeftoverCount, string? Directory) CleanUpBoxStorageDirectory(Box box)
    {
        try
        {
            var fullStoragePath = _storage.Resolve(box);
            if (!Directory.Exists(fullStoragePath)) return default;

            var leftoverCount = Directory.GetFileSystemEntries(fullStoragePath).Length;
            if (leftoverCount > 0) return (leftoverCount, fullStoragePath);
            Directory.Delete(fullStoragePath, recursive: false);
        }
        catch
        {
            // Storage cleanup is best-effort.
        }
        return default;
    }

    private sealed record RestorePlan(
        string SourcePath,
        string TargetPath,
        bool IsDirectory,
        bool RestoredToOriginal,
        bool RestoredToDesktop);
}
