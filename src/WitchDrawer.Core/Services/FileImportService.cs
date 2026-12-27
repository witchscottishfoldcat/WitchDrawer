using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Services;

internal sealed class FileImportService(
    BoxRepository boxesRepo,
    ItemRepository itemsRepo,
    BoxStoragePathResolver _storage,
    FileOperationCoordinator _operations,
    BoxChangeNotifier Changes)
{
    public async Task<DrawerItem> ImportPathAsync(
        Guid boxId,
        string sourcePath,
        int? gridColumn = null,
        int? gridRow = null,
        CancellationToken cancellationToken = default,
        int capacity = int.MaxValue)
    {
        var result = await ImportPathsAsync(boxId, [new(sourcePath, gridColumn, gridRow)], capacity, cancellationToken);
        if (result.Failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(result.Failure);
        return result.Imported.Single();
    }

    public Task<FileImportResult> ImportPathsAsync(Guid boxId, IReadOnlyList<FileImportRequest> requests,
        int capacity = int.MaxValue, CancellationToken cancellationToken = default, int? mappingListIndex = null)
    {
        var snapshot = requests.ToArray();
        return _operations.RunExclusiveAsync(() => ImportBatchAsync(boxId, snapshot, capacity, cancellationToken, mappingListIndex), cancellationToken);
    }

    private async Task<FileImportResult> ImportBatchAsync(Guid boxId, FileImportRequest[] requests,
        int capacity, CancellationToken cancellationToken, int? mappingListIndex)
    {
        var box = await boxesRepo.GetBoxAsync(boxId, cancellationToken)
            ?? throw new InvalidOperationException("Box does not exist.");
        if (box.Type == BoxType.Todo)
            throw new InvalidOperationException("Todo boxes do not accept files.");

        var imported = new List<DrawerItem>();
        var deferred = new List<PendingFileOperation>();
        Exception? failure = null;
        try
        {
            var sortOrder = await itemsRepo.GetNextItemSortOrderAsync(boxId, cancellationToken);
            // Insert a list drop in one transaction, shifting the existing rows only once.
            const int defaultChunkSize = 32;
            var chunkSize = box.Type == BoxType.Mapping && mappingListIndex.HasValue
                ? Math.Max(1, requests.Length) : defaultChunkSize;
            FileNameService.Batch? names = null;
            var planned = new List<PendingFileOperation>(defaultChunkSize);
            var mappings = new List<DrawerItem>(chunkSize);
            for (var offset = 0; offset < requests.Length && failure is null; offset += chunkSize)
            {
                planned.Clear();
                mappings.Clear();
                try
                {
                    if (box.Type != BoxType.Mapping)
                        names ??= await _operations.CreateImportNamesAsync(box.Id, _storage.EnsureDirectory(box), cancellationToken);
                    for (var i = offset; i < Math.Min(requests.Length, offset + chunkSize); i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var item = CreateImportItem(box, requests[i], sortOrder++, names);
                        if (box.Type == BoxType.Mapping)
                        {
                            mappings.Add(item);
                            continue;
                        }

                        // A source may still exist because its move is planned or awaiting permission.
                        if (Overlaps(planned, item) || Overlaps(deferred, item))
                            throw new IOException(Strings.Get("MovePathsChanged"));

                        planned.Add(new PendingFileOperation(Guid.NewGuid(), PendingFileOperationKind.Import,
                            item.Id, item.SourcePath!, item.StoredPath!, item.ItemKind == ItemKind.Directory, item));
                    }
                }
                catch (Exception exception)
                {
                    // Preserve the valid prefix even when the next source is invalid.
                    failure = exception;
                }

                try
                {
                    if (planned.Count > 0)
                        await _operations.MoveImportsAsync(planned, capacity, deferred, imported, cancellationToken);
                    if (mappings.Count > 0)
                    {
                        var shifts = mappingListIndex is int index
                            ? await MappingListLayout.InsertAsync(itemsRepo, box.Id, index, mappings, cancellationToken)
                            : null;
                        await itemsRepo.AddItemsAsync(mappings, cancellationToken, shifts, capacity);
                        imported.AddRange(mappings);
                    }
                }
                catch (Exception exception) { failure = exception; }
            }

            if (deferred.Count > 0)
            {
                var moveFailure = await _operations.CompleteAuthorizedMovesAsync(
                    deferred, move => imported.Add(move.ResultItem!), cancellationToken);
                failure = moveFailure ?? failure;
                imported.Sort((left, right) => left.SortOrder.CompareTo(right.SortOrder));
            }
        }
        finally
        {
            if (imported.Count > 0) Changes.Publish(boxId);
        }
        return new FileImportResult(imported, failure);
    }

    private static bool Overlaps(List<PendingFileOperation> moves, DrawerItem item)
        => moves.Any(move => PathSafety.PathsEqual(move.SourcePath, item.SourcePath)
            || (move.IsDirectory && PathSafety.IsSameOrDescendant(item.SourcePath!, move.SourcePath))
            || (item.ItemKind == ItemKind.Directory && PathSafety.IsSameOrDescendant(move.SourcePath, item.SourcePath!)));

    private DrawerItem CreateImportItem(Box box, FileImportRequest request, int sortOrder, FileNameService.Batch? names)
    {
        var source = Path.GetFullPath(request.Path);
        if (names is not null) _storage.ValidateImportSource(source);
        source = PathSafety.GetFullExistingPath(source);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
        var kind = Directory.Exists(source) ? ItemKind.Directory : ItemKind.File;
        var target = names?.Allocate(name, kind == ItemKind.Directory);
        if (target is not null)
        {
            _storage.ValidateItem(box.Id, target);
            name = Path.GetFileName(target);
        }
        var now = DateTimeOffset.UtcNow;
        return new DrawerItem(Guid.NewGuid(), box.Id, name, kind, source, target, sortOrder, now, now,
            request.GridColumn, request.GridRow);
    }
}
