using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Services;

internal sealed class FileTransferService(
    BoxRepository boxesRepo,
    ItemRepository itemsRepo,
    BoxStoragePathResolver _storage,
    FileOperationCoordinator _operations,
    BoxChangeNotifier Changes)
{
    public Task UpdateItemGridPositionAsync(
        Guid itemId,
        int? gridColumn,
        int? gridRow,
        CancellationToken cancellationToken = default,
        Guid? expectedBoxId = null)
    {
        return _operations.RunExclusiveAsync(() => itemsRepo.UpdateItemGridPositionAsync(itemId, gridColumn, gridRow, cancellationToken, expectedBoxId), cancellationToken);
    }

    public Task UpdateItemGridPositionsAsync(
        IReadOnlyDictionary<Guid, (int GridColumn, int GridRow)> positions,
        CancellationToken cancellationToken = default,
        Guid? expectedBoxId = null)
    {
        var snapshot = positions.ToDictionary(entry => entry.Key, entry => entry.Value);
        return _operations.RunExclusiveAsync(() => itemsRepo.UpdateItemGridPositionsAsync(snapshot, cancellationToken, expectedBoxId), cancellationToken);
    }

    public Task MoveItemToBoxAsync(
        Guid itemId,
        Guid targetBoxId,
        int? gridColumn = null,
        int? gridRow = null,
        CancellationToken cancellationToken = default,
        int capacity = int.MaxValue,
        Guid? expectedBoxId = null,
        int? mappingListIndex = null)
        => _operations.RunExclusiveAsync(() => MoveItemToBoxCoreAsync(itemId, targetBoxId, gridColumn, gridRow,
            cancellationToken, capacity, expectedBoxId, mappingListIndex), cancellationToken);

    private async Task MoveItemToBoxCoreAsync(
        Guid itemId, Guid targetBoxId, int? gridColumn, int? gridRow, CancellationToken cancellationToken,
        int capacity, Guid? expectedBoxId, int? mappingListIndex)
    {
        var item = await itemsRepo.GetItemAsync(itemId, cancellationToken)
            ?? throw new InvalidOperationException("Item does not exist.");
        if (expectedBoxId.HasValue && item.BoxId != expectedBoxId)
        {
            throw new InvalidOperationException(Strings.Get("TheFileMovedToAnotherBoxRefreshAndTry"));
        }

        var sourceBox = await boxesRepo.GetBoxAsync(item.BoxId, cancellationToken)
            ?? throw new InvalidOperationException("Source box does not exist.");
        var targetBox = await boxesRepo.GetBoxAsync(targetBoxId, cancellationToken)
            ?? throw new InvalidOperationException("Target box does not exist.");

        if (sourceBox.Type == BoxType.Todo || targetBox.Type == BoxType.Todo)
        {
            throw new InvalidOperationException("Files cannot be moved into or out of a todo box.");
        }

        if (item.BoxId == targetBoxId)
        {
            await itemsRepo.UpdateItemGridPositionAsync(itemId, gridColumn, gridRow, cancellationToken, item.BoxId);
            Changes.Publish(targetBoxId);
            return;
        }

        var targetSortOrder = await itemsRepo.GetNextItemSortOrderAsync(targetBoxId, cancellationToken);
        var sourcePath = item.SourcePath;
        var storedPath = item.StoredPath;
        var displayName = item.DisplayName;
        var isDirectory = item.ItemKind == ItemKind.Directory;

        if (targetBox.Type == BoxType.Mapping)
        {
            if (!string.IsNullOrWhiteSpace(item.StoredPath))
            {
                throw new InvalidOperationException("Stored items cannot be moved into a mapping box.");
            }

            storedPath = null;
        }
        else
        {
            if (sourceBox.Type == BoxType.Mapping)
            {
                throw new InvalidOperationException("Mapping references cannot be moved into a storage box.");
            }

            var sourceFilePath = item.EffectivePath;
            if (string.IsNullOrWhiteSpace(sourceFilePath))
            {
                throw new InvalidOperationException("Item has no file path.");
            }

            var fullSourcePath = PathSafety.GetFullExistingPath(sourceFilePath);
            if (!string.IsNullOrWhiteSpace(item.StoredPath))
            {
                _storage.ValidateItem(item.BoxId, fullSourcePath);
                await _operations.EnsureSingleOwnerAsync(item, cancellationToken);
            }

            var storageRoot = _storage.EnsureDirectory(targetBox);
            var targetPath = Path.Combine(storageRoot, displayName);
            PathSafety.EnsureChildPath(storageRoot, targetPath);

            displayName = Path.GetFileName(targetPath);
            storedPath = targetPath;

            var resultItem = item with
            {
                BoxId = targetBox.Id,
                DisplayName = displayName,
                StoredPath = storedPath,
                SortOrder = targetSortOrder,
                GridColumn = gridColumn,
                GridRow = gridRow
            };
            var operation = new PendingFileOperation(
                Guid.NewGuid(), PendingFileOperationKind.Move, item.Id,
                fullSourcePath, targetPath, isDirectory, resultItem);
            await _operations.ExecuteJournaledOperationAsync(operation, cancellationToken, capacity: capacity);
            Changes.Publish(sourceBox.Id, targetBox.Id);

            return;
        }

        Dictionary<Guid, (int GridColumn, int GridRow)>? shifts = null;
        if (mappingListIndex is int index)
        {
            var incoming = new[] { item };
            shifts = await MappingListLayout.InsertAsync(itemsRepo, targetBox.Id, index, incoming, cancellationToken);
            gridColumn = incoming[0].GridColumn;
            gridRow = incoming[0].GridRow;
        }

        await itemsRepo.MoveItemToBoxAsync(
            item,
            targetBox.Id,
            displayName,
            sourcePath,
            storedPath,
            targetSortOrder,
            gridColumn,
            gridRow,
            cancellationToken,
            shifts,
            capacity);
        Changes.Publish(sourceBox.Id, targetBox.Id);
    }

    public Task<string> ExportItemToDirectoryAsync(
        Guid itemId,
        string targetDirectory,
        CancellationToken cancellationToken = default,
        Guid? expectedBoxId = null)
        => _operations.RunExclusiveAsync(() => ExportItemToDirectoryCoreAsync(itemId, targetDirectory, cancellationToken, expectedBoxId), cancellationToken);

    private async Task<string> ExportItemToDirectoryCoreAsync(
        Guid itemId, string targetDirectory, CancellationToken cancellationToken, Guid? expectedBoxId)
    {
        var item = await itemsRepo.GetItemAsync(itemId, cancellationToken)
            ?? throw new InvalidOperationException("Item does not exist.");
        if (expectedBoxId.HasValue && item.BoxId != expectedBoxId)
        {
            throw new InvalidOperationException(Strings.Get("TheFileMovedToAnotherBoxRefreshAndTry"));
        }


        if (string.IsNullOrWhiteSpace(item.StoredPath))
        {
            throw new InvalidOperationException("Only stored items can be exported.");
        }

        var sourcePath = PathSafety.GetFullExistingPath(item.StoredPath);
        _storage.ValidateItem(item.BoxId, sourcePath);
        await _operations.EnsureSingleOwnerAsync(item, cancellationToken);

        var fullTargetDirectory = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(fullTargetDirectory);

        var displayName = string.IsNullOrWhiteSpace(item.DisplayName)
            ? Path.GetFileName(sourcePath)
            : item.DisplayName;
        var isDirectory = item.ItemKind == ItemKind.Directory;
        var targetPath = Path.Combine(fullTargetDirectory, displayName);
        PathSafety.EnsureChildPath(fullTargetDirectory, targetPath);

        var operation = new PendingFileOperation(
            Guid.NewGuid(), PendingFileOperationKind.Remove, itemId,
            sourcePath, targetPath, isDirectory, null);
        var completed = await _operations.ExecuteJournaledOperationAsync(operation, cancellationToken,
            onCommitted: () => Changes.Publish(item.BoxId));
        return completed.TargetPath;
    }
}
