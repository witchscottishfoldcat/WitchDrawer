using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;
using Microsoft.Data.Sqlite;

namespace WitchDrawer.Core.Services;

internal sealed partial class FileOperationCoordinator(
    ItemRepository itemsRepo,
    FileJournalRepository journalRepo,
    AppPaths _paths,
    BoxStoragePathResolver _storage,
    IAuthorizedFileMover? _authorizedMover,
    BoxChangeNotifier changes,
    Func<string, IRenameSource?>? openRenameSource)
{
    private readonly List<string> _recoveryWarnings = [];
    private volatile bool _retryPendingRecoveryOnRead;
    internal IReadOnlyList<string> RecoveryWarnings => _recoveryWarnings;
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    // Queue before dispatching to the worker pool. A later import must not race ahead
    // of a deletion that has already been requested for the same box.
    internal async Task<T> RunExclusiveAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        using var batch = changes.BeginBatch();
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(work, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Publish even a partially completed batch, after releasing the file gate.
            Gate.Release();
        }
    }

    internal Task RunExclusiveAsync(Func<Task> work, CancellationToken cancellationToken)
        => RunExclusiveAsync(async () =>
        {
            await work();
            return true;
        }, cancellationToken);
    internal async Task CopyAsync(PendingFileOperation operation, int capacity, CancellationToken cancellationToken)
    {
        await journalRepo.AddPendingFileOperationAsync(operation, cancellationToken, capacity);
        try
        {
            await SafeFileOps.CopyAsync(operation.SourcePath, operation.TargetPath, operation.IsDirectory, cancellationToken, operation.Id);
        }
        catch
        {
            var stage = SafeFileOps.CreateStagingPath(operation.TargetPath, operation.Id);
            if (!PathExists(stage)) await ClearPendingOperationAsync(operation.Id);
            else _retryPendingRecoveryOnRead = true;
            throw;
        }
        await CompleteJournaledOperationAsync(operation);
    }

    internal async Task RenameAsync(PendingFileOperation operation, bool caseOnly, CancellationToken cancellationToken)
    {
        await journalRepo.AddPendingFileOperationAsync(operation, cancellationToken);
        try
        {
            if (caseOnly)
            {
                var stage = SafeFileOps.CreateStagingPath(operation.TargetPath, operation.Id);
                await MoveAsync(operation.SourcePath, stage, operation.IsDirectory, cancellationToken);
                await MoveAsync(stage, operation.TargetPath, operation.IsDirectory, CancellationToken.None);
            }
            else await MoveAsync(operation.SourcePath, operation.TargetPath, operation.IsDirectory, cancellationToken, operation.Id);
        }
        catch
        {
            _retryPendingRecoveryOnRead = true;
            await TryClearAbortedOperationAsync(operation);
            throw;
        }
        await CompleteJournaledOperationAsync(operation);
    }

    internal static HashSet<string> GetPendingTargetPaths(IEnumerable<PendingFileOperation> operations)
        => operations.Select(operation => PathSafety.GetComparisonPath(operation.TargetPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // A missing file still belongs to its record. Only the item being renamed
    // can reuse its own path, and only when no other row also claims it.
    internal async Task<HashSet<string>> GetReservedStoragePathsAsync(
        Guid boxId, IEnumerable<PendingFileOperation> pending, CancellationToken token, DrawerItem? renaming = null)
    {
        var reserved = GetPendingTargetPaths(pending);
        var source = renaming is null ? null : PathSafety.GetComparisonPath(renaming.StoredPath!);
        await foreach (var path in itemsRepo.ReadStoredPathsAsync(boxId, renaming?.Id, token))
        {
            var normalized = PathSafety.GetComparisonPath(path);
            if (string.Equals(normalized, source, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Strings.Get("DuplicateStoredPath"));
            reserved.Add(normalized);
        }
        return reserved;
    }

    internal async Task EnsureSingleOwnerAsync(DrawerItem item, CancellationToken token)
    {
        var source = PathSafety.GetComparisonPath(item.StoredPath!);
        await foreach (var path in itemsRepo.ReadStoredPathsAsync(item.BoxId, item.Id, token))
        {
            if (string.Equals(PathSafety.GetComparisonPath(path), source, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Strings.Get("DuplicateStoredPath"));
        }
    }

    internal async Task<PendingFileOperation> ExecuteJournaledOperationAsync(
        PendingFileOperation operation,
        CancellationToken cancellationToken,
        int capacity = int.MaxValue,
        Action? onCommitted = null)
    {
        var currentItem = await itemsRepo.GetItemAsync(operation.ItemId, cancellationToken);
        if (currentItem is null || !PathSafety.PathsEqual(currentItem.StoredPath, operation.SourcePath))
            throw new InvalidOperationException(Strings.Get("TheFileWasMovedOrRemovedByAnotherOperation"));
        if (operation.ResultItem is { } destination)
            _storage.ValidateItem(destination.BoxId, operation.TargetPath);
        var pending = await journalRepo.GetPendingFileOperationsAsync(cancellationToken);
        var reserved = operation.ResultItem is { } targetItem
            ? await GetReservedStoragePathsAsync(targetItem.BoxId, pending, cancellationToken)
            : GetPendingTargetPaths(pending);
        var target = await Task.Run(() => FileNameService.GetUniqueDestinationPath(
            Path.GetDirectoryName(operation.TargetPath)!, Path.GetFileName(operation.TargetPath),
            operation.IsDirectory, reserved), cancellationToken);
        operation = operation with
        {
            TargetPath = target,
            ResultItem = operation.ResultItem is null ? null : operation.ResultItem with
            {
                StoredPath = target,
                DisplayName = Path.GetFileName(target)
            }
        };
        await journalRepo.AddPendingFileOperationAsync(operation, cancellationToken, capacity);
        if (!await TryMoveReservedAsync(operation, cancellationToken))
        {
            var failure = await CompleteAuthorizedMovesAsync([operation], _ => onCommitted?.Invoke(), cancellationToken);
            if (failure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            return operation;
        }
        await CompleteJournaledOperationAsync(operation);
        onCommitted?.Invoke();
        return operation;
    }

    private Task MoveAsync(string source, string target, bool isDirectory, CancellationToken token, Guid? id = null)
        => SafeFileOps.MoveAsync(source, target, isDirectory, token, id, openRenameSource: openRenameSource);

    private async Task<bool> TryMoveReservedAsync(
        PendingFileOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            // RunExclusiveAsync already dispatched this operation to a worker.
            SafeFileOps.Move(
                operation.SourcePath,
                operation.TargetPath,
                operation.IsDirectory,
                cancellationToken,
                operation.Id,
                // Only new imports need this check. Legacy trees can still be
                // returned by a same-volume rename without following their links.
                rejectNestedReparsePoints: operation.Kind == PendingFileOperationKind.Import,
                openRenameSource: openRenameSource);
            return true;
        }
        catch (Exception exception) when (_authorizedMover is not null
            && operation.Kind is PendingFileOperationKind.Import or PendingFileOperationKind.Remove
            && (exception is UnauthorizedAccessException || exception.HResult == unchecked((int)0x80070005)))
        {
            // Retain the intent and its reserved target while waiting for Shell authorization.
            return false;
        }
        catch
        {
            _retryPendingRecoveryOnRead = true;
            await TryClearAbortedOperationAsync(operation);
            throw;
        }
    }

    private async Task TryClearAbortedOperationAsync(PendingFileOperation operation)
    {
        var stage = SafeFileOps.CreateStagingPath(operation.TargetPath, operation.Id);
        var held = SafeFileOps.CreateHeldSourcePath(operation.SourcePath, operation.Id);
        if (PathExists(operation.SourcePath)
            && !PathExists(stage)
            && !PathExists(held))
        {
            await ClearPendingOperationAsync(operation.Id);
        }
    }

    internal async Task CompleteJournaledOperationAsync(PendingFileOperation operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await Task.Run(() => journalRepo.CompletePendingFileOperationAsync(operation, CancellationToken.None));
                return;
            }
            catch (SqliteException exception) when (attempt < 2 && exception.SqliteErrorCode is 5 or 6)
            {
                await Task.Delay(100 * (attempt + 1));
            }
            catch (Exception exception)
            {
                throw await CreateCompletionFailureAsync(operation, exception);
            }
        }
    }

    private async Task<Exception> CreateCompletionFailureAsync(
        PendingFileOperation operation,
        Exception cause)
    {
        if (operation.Kind == PendingFileOperationKind.Copy)
        {
            _retryPendingRecoveryOnRead = true;
            return new IOException(Strings.Format("TheCopyRecordHasNotBeenSavedItWill", operation.TargetPath), cause);
        }
        // The file move already finished but the database commit failed. Best effort: put
        // the entry back at its original path so the user sees a clean failure. The journal
        // is only cleared after the restore succeeds, so a crash or a failed restore is
        // still recoverable on the next startup or read (the file then stays at the target
        // and recovery completes the commit instead).
        if (!PathExists(operation.SourcePath)
            && PathExists(operation.TargetPath)
            && await TryMoveBackAsync(operation))
        {
            try
            {
                await ClearPendingOperationAsync(operation.Id);
            }
            catch
            {
                // The journal survives; recovery recognizes the restored state and drops it.
                _retryPendingRecoveryOnRead = true;
            }

            return new IOException(Strings.Get("TheRecordCouldNotBeSavedTheFileWas"), cause);
        }

        _retryPendingRecoveryOnRead = true;
        return new IOException(
            Strings.Format("TheMoveRecordHasNotBeenSavedItWill", operation.TargetPath)
            + Strings.Format("AndTheRecoveryStagingFile", SafeFileOps.CreateHeldSourcePath(operation.TargetPath, operation.Id))
            + SafeFileOps.CreateStagingPath(operation.SourcePath, operation.Id),
            cause);
    }

    private async Task<bool> TryMoveBackAsync(PendingFileOperation operation)
    {
        try
        {
            // Persist the reverse direction before creating any reverse staging artifacts.
            await Task.Run(() => journalRepo.BeginFileOperationCompensationAsync(operation.Id));
            await MoveAsync(
                operation.TargetPath,
                operation.SourcePath,
                operation.IsDirectory,
                CancellationToken.None,
                operation.Id);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal async Task RetryPendingRecoveryOnReadAsync(CancellationToken cancellationToken)
    {
        if (!_retryPendingRecoveryOnRead)
        {
            return;
        }

        await Task.Run(() => RecoverPendingFileOperationsAsync(cancellationToken), cancellationToken);
        _retryPendingRecoveryOnRead = _recoveryWarnings.Count > 0;
    }

    internal async Task RecoverPendingFileOperationsAsync(CancellationToken cancellationToken)
    {
        // Serialize with ExecuteJournaledOperationAsync: recovery inspects journal entries and
        // staging/held artifacts, so it must never run while a live move is in flight.
        await Gate.WaitAsync(cancellationToken);
        try
        {
            _recoveryWarnings.Clear();
            var operations = await journalRepo.GetPendingFileOperationsAsync(cancellationToken);
            foreach (var operation in operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await RecoverPendingFileOperationAsync(operation, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _recoveryWarnings.Add($"{operation.SourcePath} → {operation.TargetPath}: {exception.Message}");
                }
            }
            _retryPendingRecoveryOnRead = _recoveryWarnings.Count > 0;
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task RecoverPendingFileOperationAsync(
        PendingFileOperation operation,
        CancellationToken cancellationToken)
    {
        if (operation.Kind == PendingFileOperationKind.Copy)
        {
            await RecoverCopyAsync(operation, cancellationToken);
            return;
        }
        if (operation.Kind == PendingFileOperationKind.Rename)
        {
            await RecoverRenameAsync(operation, cancellationToken);
            return;
        }
        var storedPath = operation.Kind == PendingFileOperationKind.Remove
            ? operation.SourcePath
            : operation.TargetPath;
        if (operation.ResultItem is { } destination)
            _storage.ValidateItem(destination.BoxId, storedPath);
        else if (await itemsRepo.GetItemAsync(operation.ItemId, cancellationToken) is { } source)
            _storage.ValidateItem(source.BoxId, storedPath);
        else
            PathSafety.EnsureChildPath(_paths.BoxesDirectory, storedPath);

        if (operation.IsCompensating)
        {
            await RecoverCompensationAsync(operation, cancellationToken);
            return;
        }

        var stage = SafeFileOps.CreateStagingPath(operation.TargetPath, operation.Id);
        var held = SafeFileOps.CreateHeldSourcePath(operation.SourcePath, operation.Id);
        if (PathExists(held))
        {
            // A crash or cleanup failure may have left a changed or partially deleted
            // source. Do not make the destination authoritative without inspection.
            if (PathExists(operation.TargetPath))
            {
                throw new IOException(Strings.Format("TheStagedSourceIsStillAtAndTheDestination", held));
            }
        }

        var currentItem = await itemsRepo.GetItemAsync(operation.ItemId, cancellationToken);
        var databaseCommitted = operation.Kind switch
        {
            PendingFileOperationKind.Import => currentItem is not null,
            PendingFileOperationKind.Move => currentItem is not null
                && PathSafety.PathsEqual(currentItem.StoredPath, operation.TargetPath),
            PendingFileOperationKind.Remove => currentItem is null,
            _ => throw new InvalidOperationException($"Unknown file operation: {operation.Kind}")
        };
        if (databaseCommitted)
        {
            await journalRepo.RemovePendingFileOperationAsync(operation.Id, cancellationToken);
            return;
        }

        var sourceExists = PathExists(operation.SourcePath);
        var targetExists = PathExists(operation.TargetPath);
        var heldExists = PathExists(held);

        if (targetExists)
        {
            if (sourceExists)
            {
                throw new IOException(
                    $"File move recovery needs inspection: both source and target exist: {operation.SourcePath}, {operation.TargetPath}");
            }

            switch (operation.Kind)
            {
                case PendingFileOperationKind.Import:
                case PendingFileOperationKind.Move:
                case PendingFileOperationKind.Remove:
                    await journalRepo.CompletePendingFileOperationAsync(operation, CancellationToken.None);
                    break;
            }
            return;
        }

        if (heldExists && !sourceExists)
        {
            await Task.Run(() =>
            {
                var sourceParent = Path.GetDirectoryName(operation.SourcePath)
                    ?? throw new IOException("Original source directory is unavailable.");
                PathSafety.EnsureChildPath(sourceParent, operation.SourcePath);
                if (operation.IsDirectory)
                {
                    Directory.Move(held, operation.SourcePath);
                }
                else
                {
                    File.Move(held, operation.SourcePath);
                }
            }, cancellationToken);
            sourceExists = true;
            heldExists = false;
        }

        if (!sourceExists || heldExists)
        {
            throw new IOException(
                $"File move recovery needs inspection: source is unavailable: {operation.SourcePath}");
        }

        await Task.Run(
            () => SafeFileOps.DeleteRecoveryArtifact(stage, operation.IsDirectory),
            cancellationToken);
        await journalRepo.RemovePendingFileOperationAsync(operation.Id, cancellationToken);
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    private async Task RecoverCompensationAsync(PendingFileOperation operation, CancellationToken cancellationToken)
    {
        var stage = SafeFileOps.CreateStagingPath(operation.SourcePath, operation.Id);
        var held = SafeFileOps.CreateHeldSourcePath(operation.TargetPath, operation.Id);
        if (PathExists(operation.SourcePath))
        {
            if (PathExists(operation.TargetPath) || PathExists(held))
            {
                throw new IOException(Strings.Format("RecoveryCopiesNeedManualReview", operation.SourcePath, operation.TargetPath, held));
            }
        }
        else
        {
            if (PathExists(held))
            {
                if (PathExists(operation.TargetPath))
                {
                    throw new IOException(Strings.Format("RecoveryCopiesNeedManualReview2", operation.TargetPath, held));
                }
                // Before reverse promotion, the held copy is still complete. Restore it
                // to the forward target, discard the partial reverse copy and retry.
                PathSafety.EnsureChildPath(Path.GetDirectoryName(operation.TargetPath)!, operation.TargetPath);
                if (operation.IsDirectory)
                {
                    Directory.Move(held, operation.TargetPath);
                }
                else
                {
                    File.Move(held, operation.TargetPath);
                }
            }
            if (!PathExists(operation.TargetPath))
            {
                throw new IOException(Strings.Format("RecoverySourceUnavailableCheck", operation.TargetPath, held, stage));
            }
            SafeFileOps.DeleteRecoveryArtifact(stage, operation.IsDirectory);
            await MoveAsync(operation.TargetPath, operation.SourcePath,
                operation.IsDirectory, cancellationToken, operation.Id);
        }
        SafeFileOps.DeleteRecoveryArtifact(stage, operation.IsDirectory);
        await journalRepo.RemovePendingFileOperationAsync(operation.Id, cancellationToken);
    }

    private Task ClearPendingOperationAsync(Guid operationId) => Task.Run(
        () => journalRepo.RemovePendingFileOperationAsync(operationId, CancellationToken.None));

    private async Task RecoverCopyAsync(PendingFileOperation operation, CancellationToken cancellationToken)
    {
        _storage.ValidateItem(operation.ResultItem!.BoxId, operation.TargetPath);
        var stage = SafeFileOps.CreateStagingPath(operation.TargetPath, operation.Id);
        if (PathExists(stage) && PathExists(operation.TargetPath))
            throw new IOException(Strings.Get("BothTheStagedCopyAndTheDestinationExistKeep"));
        if (await itemsRepo.GetItemAsync(operation.ItemId, cancellationToken) is { } current)
        {
            if (!PathSafety.PathsEqual(current.StoredPath, operation.TargetPath))
                throw new IOException(Strings.Get("TheCopyRecordDoesNotMatchTheDestinationKeep"));
            await journalRepo.RemovePendingFileOperationAsync(operation.Id, cancellationToken);
            return;
        }
        if (PathExists(operation.TargetPath))
        {
            await journalRepo.CompletePendingFileOperationAsync(operation, CancellationToken.None);
            return;
        }
        // A staging copy was never promoted and may be incomplete. Preserve it if
        // the original has also disappeared; otherwise the untouched source wins.
        if (!PathExists(operation.SourcePath)) throw new IOException(Strings.Get("TheCopySourceIsUnavailableKeepTheStagedCopy"));
        SafeFileOps.DeleteRecoveryArtifact(stage, operation.IsDirectory);
        await journalRepo.RemovePendingFileOperationAsync(operation.Id, cancellationToken);
    }

    private async Task RecoverRenameAsync(PendingFileOperation operation, CancellationToken cancellationToken)
    {
        _storage.ValidateItem(operation.ResultItem!.BoxId, operation.SourcePath);
        _storage.ValidateItem(operation.ResultItem!.BoxId, operation.TargetPath);
        if (operation.IsCompensating)
        {
            await RecoverCompensationAsync(operation, cancellationToken);
            return;
        }
        var stage = SafeFileOps.CreateStagingPath(operation.TargetPath, operation.Id);
        var caseOnly = PathSafety.PathsEqual(operation.SourcePath, operation.TargetPath);
        if (!caseOnly)
        {
            await RecoverPendingFileOperationAsync(operation with { Kind = PendingFileOperationKind.Move }, cancellationToken);
            return;
        }
        if (PathExists(stage))
        {
            if (PathExists(operation.TargetPath)) throw new IOException(Strings.Get("TheOriginalRenameLocationIsOccupiedAgainKeepThe"));
            await MoveAsync(stage, operation.TargetPath, operation.IsDirectory, cancellationToken);
            await journalRepo.CompletePendingFileOperationAsync(operation, CancellationToken.None);
            return;
        }
        var current = await itemsRepo.GetItemAsync(operation.ItemId, cancellationToken);
        if (current is not null && PathSafety.PathsEqual(current.StoredPath, operation.TargetPath)
            && current.DisplayName == operation.ResultItem?.DisplayName)
        {
            await journalRepo.RemovePendingFileOperationAsync(operation.Id, cancellationToken);
            return;
        }
        var targetRenamed = PathExists(operation.TargetPath) && Directory.EnumerateFileSystemEntries(
            Path.GetDirectoryName(operation.TargetPath)!).Any(path => Path.GetFileName(path) == Path.GetFileName(operation.TargetPath));
        if (targetRenamed)
        {
            await journalRepo.CompletePendingFileOperationAsync(operation, CancellationToken.None);
            return;
        }
        // Reuse the move recovery checks (including held sources and partial copies)
        // only when the forward rename has not reached its final name yet.
        await RecoverPendingFileOperationAsync(operation with { Kind = PendingFileOperationKind.Move }, cancellationToken);
    }
}
