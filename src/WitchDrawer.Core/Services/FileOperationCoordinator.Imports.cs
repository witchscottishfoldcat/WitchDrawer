using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;

namespace WitchDrawer.Core.Services;

internal sealed partial class FileOperationCoordinator
{
    internal async Task<FileNameService.Batch> CreateImportNamesAsync(Guid boxId, string root, CancellationToken token)
        => new(root, await GetReservedStoragePathsAsync(boxId, await journalRepo.GetPendingFileOperationsAsync(token), token));

    internal async Task MoveImportsAsync(IReadOnlyList<PendingFileOperation> planned, int capacity,
        List<PendingFileOperation> deferred, List<DrawerItem> imported, CancellationToken token)
    {
        // Commit the intents before touching files. Never hold a write transaction
        // while moving data or waiting for Shell authorization.
        var reserved = await journalRepo.ReserveAsync(planned, capacity, token);
        var moved = new List<PendingFileOperation>(reserved);
        var attempted = 0;
        try
        {
            while (attempted < reserved)
            {
                token.ThrowIfCancellationRequested();
                var operation = planned[attempted];
                _storage.ValidateImportSource(operation.SourcePath);
                _storage.ValidateItem(operation.ResultItem!.BoxId, operation.TargetPath);
                PathSafety.GetFullExistingPath(operation.SourcePath);
                if (Directory.Exists(operation.SourcePath) != operation.IsDirectory)
                    throw new IOException(Strings.Get("TheImportSourceChangedTypeRefreshAndTryAgain"));

                attempted++; // TryMoveReservedAsync owns cleanup from this point.
                if (await TryMoveReservedAsync(operation, token)) moved.Add(operation);
                else deferred.Add(operation);
            }
        }
        finally
        {
            try
            {
                await CommitMovedImportsAsync(moved, imported);
            }
            finally
            {
                // Cancellation and validation errors must not leave unused reservations.
                for (var i = attempted; i < reserved; i++)
                {
                    try { await ClearPendingOperationAsync(planned[i].Id); }
                    catch { _retryPendingRecoveryOnRead = true; }
                }
            }
        }
        if (reserved < planned.Count) throw new BoxFullException();
    }

    private async Task CommitMovedImportsAsync(List<PendingFileOperation> moved, List<DrawerItem> imported)
    {
        if (moved.Count > 1)
        {
            try
            {
                await journalRepo.CompleteBatchAsync(moved, CancellationToken.None);
            }
            catch (Exception)
            {
                // The transaction rolled back. Retry individually so a bad row
                // gets its own compensation without stranding the other files.
                await CommitIndividuallyAsync(moved, imported);
                return;
            }
            imported.AddRange(moved.Select(operation => operation.ResultItem!));
        }
        else if (moved.Count == 1)
        {
            await CompleteJournaledOperationAsync(moved[0]);
            imported.Add(moved[0].ResultItem!);
        }
    }

    private async Task CommitIndividuallyAsync(List<PendingFileOperation> moved, List<DrawerItem> imported)
    {
        Exception? failure = null;
        foreach (var operation in moved)
        {
            try
            {
                await CompleteJournaledOperationAsync(operation);
                imported.Add(operation.ResultItem!);
            }
            catch (Exception exception) { failure ??= exception; }
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }
}
