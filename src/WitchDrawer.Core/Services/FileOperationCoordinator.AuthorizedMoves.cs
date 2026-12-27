using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;

namespace WitchDrawer.Core.Services;

internal sealed partial class FileOperationCoordinator
{
    // Called with the file gate held. Windows can cancel a batch after moving a prefix.
    // Reconcile every intent even if PerformOperations failed or cancellation was requested.
    internal async Task<Exception?> CompleteAuthorizedMovesAsync(
        IReadOnlyList<PendingFileOperation> operations, Action<PendingFileOperation> onCommitted,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        var submitted = false;
        try
        {
            var moves = new List<FileMoveRequest>(operations.Count);
            foreach (var operation in operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = operation.SourcePath;
                var target = operation.TargetPath;
                if (!SafeFileOps.IsMissing(SafeFileOps.CreateStagingPath(target, operation.Id))
                    || !SafeFileOps.IsMissing(SafeFileOps.CreateHeldSourcePath(source, operation.Id)))
                    throw new IOException(Strings.Get("MovePathsChanged"));

                if (operation.Kind == PendingFileOperationKind.Import)
                    _storage.ValidateImportSource(source);
                if (operation.ResultItem is { } destination)
                    _storage.ValidateItem(destination.BoxId, target);
                else
                {
                    var item = await itemsRepo.GetItemAsync(operation.ItemId, cancellationToken)
                        ?? throw new IOException(Strings.Get("MovePathsChanged"));
                    _storage.ValidateItem(item.BoxId, source);
                }
                SafeFileOps.ValidateAuthorizedMove(source, target, operation.IsDirectory, cancellationToken);
                moves.Add(new FileMoveRequest(source, target));
            }
            submitted = true;
            await _authorizedMover!.MoveAsync(moves, cancellationToken);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        foreach (var operation in operations)
        {
            try
            {
                if (submitted && SafeFileOps.IsMissing(operation.SourcePath))
                {
                    var attributes = File.GetAttributes(operation.TargetPath);
                    if (attributes.HasFlag(FileAttributes.Directory) != operation.IsDirectory
                        || attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException(Strings.Get("MovePathsChanged"));
                    await CompleteJournaledOperationAsync(operation);
                    onCommitted(operation);
                }
                else
                {
                    failure ??= new IOException(Strings.Format("MoveNotCompleted", operation.SourcePath));
                    if (SafeFileOps.IsMissing(operation.TargetPath))
                        await TryClearAbortedOperationAsync(operation);
                    _retryPendingRecoveryOnRead = true;
                }
            }
            catch (Exception exception)
            {
                _retryPendingRecoveryOnRead = true;
                failure = exception;
            }
        }
        return failure;
    }
}
