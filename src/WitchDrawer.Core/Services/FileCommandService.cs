using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Services;

internal sealed class FileCommandService(
    BoxRepository boxesRepo,
    ItemRepository itemsRepo,
    FileJournalRepository journalRepo,
    AppPaths _paths,
    BoxStoragePathResolver _storage,
    FileOperationCoordinator _operations,
    BoxChangeNotifier Changes)
{
    public Task<DrawerItem> GetItemInBoxAsync(Guid boxId, Guid itemId, CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            var item = await itemsRepo.GetItemAsync(itemId, cancellationToken)
                ?? throw new InvalidOperationException(Strings.Get("TheFileWasRemovedRefreshAndTryAgain"));
            if (item.BoxId != boxId)
                throw new InvalidOperationException(Strings.Get("TheFileMovedToAnotherBoxRefreshAndTry"));
            return item;
        }, cancellationToken);

    public Task<DrawerItem> CopyPathToBoxAsync(Guid boxId, string sourcePath, CancellationToken cancellationToken = default,
        int capacity = int.MaxValue)
        => _operations.RunExclusiveAsync(() => CopyPathToBoxCoreAsync(boxId, sourcePath, cancellationToken, capacity), cancellationToken);

    private async Task<DrawerItem> CopyPathToBoxCoreAsync(Guid boxId, string sourcePath, CancellationToken cancellationToken, int capacity)
    {
        var box = await boxesRepo.GetBoxAsync(boxId, cancellationToken)
            ?? throw new InvalidOperationException(Strings.Get("TheBoxWasDeleted"));
        if (box.Type is BoxType.Mapping or BoxType.Todo)
            throw new InvalidOperationException(Strings.Get("FilesCanOnlyBeCopiedIntoNormalBoxes"));
        var fullSource = PathSafety.GetFullExistingPath(sourcePath);
        var originalPath = fullSource;
        var isDirectory = Directory.Exists(fullSource);
        if (PathSafety.IsSameOrDescendant(fullSource, _paths.BoxesDirectory))
        {
            PathSafety.EnsureChildPath(_paths.BoxesDirectory, fullSource);
            var items = await itemsRepo.GetItemsAsync(null, cancellationToken);
            var sourceItem = items.FirstOrDefault(item => item.StoredPath is not null
                && (PathSafety.PathsEqual(item.StoredPath, fullSource)
                    || (item.ItemKind == ItemKind.Directory && PathSafety.IsSameOrDescendant(fullSource, item.StoredPath))))
                ?? throw new InvalidOperationException(Strings.Get("BoxFoldersAndInternalRecoveryFilesCannotBeCopied"));
            _storage.ValidateItem(sourceItem.BoxId, fullSource);
            if (items.Any(item => item.Id != sourceItem.Id && PathSafety.PathsEqual(item.StoredPath, sourceItem.StoredPath)))
                throw new InvalidOperationException(Strings.Get("DuplicateStoredPath"));
            if (string.IsNullOrWhiteSpace(sourceItem.SourcePath))
                throw new InvalidOperationException(Strings.Get("TheSourceLocationIsUnavailableTheOriginalLocationCannot"));
            originalPath = PathSafety.PathsEqual(sourceItem.StoredPath, fullSource)
                ? sourceItem.SourcePath
                : Path.Combine(sourceItem.SourcePath, Path.GetRelativePath(
                    PathSafety.GetComparisonPath(sourceItem.StoredPath!), PathSafety.GetComparisonPath(fullSource)));
        }
        else
        {
            _storage.ValidateImportSource(fullSource);
        }
        var pending = await journalRepo.GetPendingFileOperationsAsync(cancellationToken);
        if (pending.Any(operation => PathSafety.IsSameOrDescendant(fullSource, operation.SourcePath)
            || PathSafety.IsSameOrDescendant(operation.SourcePath, fullSource)
            || PathSafety.IsSameOrDescendant(fullSource, operation.TargetPath)
            || PathSafety.IsSameOrDescendant(operation.TargetPath, fullSource)))
            throw new InvalidOperationException(Strings.Get("TheSourceFileHasAPendingRecoveryOperationComplete"));

        var storage = _storage.EnsureDirectory(box);
        var name = Path.GetFileName(fullSource.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var reserved = await _operations.GetReservedStoragePathsAsync(boxId, pending, cancellationToken);
        var target = FileNameService.GetUniqueDestinationPath(storage, name, isDirectory, reserved);
        PathSafety.EnsureChildPath(storage, target);
        var now = DateTimeOffset.UtcNow;
        var item = new DrawerItem(Guid.NewGuid(), boxId, Path.GetFileName(target),
            isDirectory ? ItemKind.Directory : ItemKind.File, originalPath, target,
            await itemsRepo.GetNextItemSortOrderAsync(boxId, cancellationToken), now, now);
        var operation = new PendingFileOperation(Guid.NewGuid(), PendingFileOperationKind.Copy,
            item.Id, fullSource, target, isDirectory, item);
        await _operations.CopyAsync(operation, capacity, cancellationToken);
        Changes.Publish(boxId);
        return item;
    }

    public Task<DrawerItem> RenameItemAsync(Guid boxId, Guid itemId, string newName, CancellationToken cancellationToken = default)
        => _operations.RunExclusiveAsync(() => RenameItemCoreAsync(boxId, itemId, newName, cancellationToken), cancellationToken);

    public static void ValidateItemName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Length > 255
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
            throw new ArgumentException(Strings.Get("TheNameCannotBeEmptyContainInvalidCharactersOr"));
        var stem = name.Split('.')[0];
        if (new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }.Contains(stem, StringComparer.OrdinalIgnoreCase)
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '1' and <= '9'))
            throw new ArgumentException(Strings.Get("WindowsReservedNamesCannotBeUsed"));
    }

    private async Task<DrawerItem> RenameItemCoreAsync(Guid boxId, Guid itemId, string newName, CancellationToken cancellationToken)
    {
        ValidateItemName(newName);
        var item = await GetItemInBoxAsync(boxId, itemId, cancellationToken);
        if (item.DisplayName == newName) return item;
        var pending = await journalRepo.GetPendingFileOperationsAsync(cancellationToken);
        if (pending.Any(operation => operation.ItemId == itemId))
            throw new InvalidOperationException(Strings.Get("TheFileHasAPendingRecoveryOperationCompleteRecovery"));
        if (item.StoredPath is null)
        {
            await itemsRepo.MoveItemToBoxAsync(item, boxId, newName, item.SourcePath, null,
                item.SortOrder, item.GridColumn, item.GridRow, cancellationToken);
            Changes.Publish(boxId);
            return item with { DisplayName = newName };
        }
        var source = PathSafety.GetFullExistingPath(item.StoredPath);
        _storage.ValidateItem(item.BoxId, source);
        var parent = Path.GetDirectoryName(source)!;
        var target = Path.Combine(parent, newName);
        var reserved = await _operations.GetReservedStoragePathsAsync(boxId, pending, cancellationToken, item);
        var caseOnly = PathSafety.PathsEqual(source, target) && !reserved.Contains(PathSafety.GetComparisonPath(target));
        if (!caseOnly)
            target = FileNameService.GetUniqueDestinationPath(parent, newName, item.ItemKind == ItemKind.Directory, reserved);
        PathSafety.EnsureChildPath(parent, target);
        var originalParent = string.IsNullOrWhiteSpace(item.SourcePath) ? null : Path.GetDirectoryName(item.SourcePath);
        var resultItem = item with
        {
            DisplayName = Path.GetFileName(target), StoredPath = target,
            SourcePath = originalParent is null ? null : Path.Combine(originalParent, Path.GetFileName(target)),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var operation = new PendingFileOperation(Guid.NewGuid(), PendingFileOperationKind.Rename,
            item.Id, source, target, item.ItemKind == ItemKind.Directory, resultItem);
        await _operations.RenameAsync(operation, caseOnly, cancellationToken);
        Changes.Publish(boxId);
        return resultItem;
    }
}
