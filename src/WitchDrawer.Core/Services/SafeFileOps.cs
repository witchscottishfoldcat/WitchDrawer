using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Localization;
namespace WitchDrawer.Core.Services;

/// <summary>
/// Moves files/directories with a cross-volume fallback (copy then delete).
/// </summary>
internal static class SafeFileOps
{
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int DirectoryMoveRetryCount = 20;
    private const FileAttributes CopyableDirectoryAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden
        | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;
    private static readonly TimeSpan DirectoryMoveRetryDelay = TimeSpan.FromMilliseconds(50);

    public static Task CopyAsync(string sourcePath, string destinationPath, bool isDirectory,
        CancellationToken cancellationToken = default, Guid? operationId = null)
        => Task.Run(() => Copy(sourcePath, destinationPath, isDirectory, cancellationToken, operationId), cancellationToken);

    private static void Copy(string sourcePath, string destinationPath, bool isDirectory,
        CancellationToken cancellationToken, Guid? operationId)
    {
        cancellationToken.ThrowIfCancellationRequested();
        sourcePath = Path.GetFullPath(sourcePath);
        destinationPath = Path.GetFullPath(destinationPath);
        GetNonReparseAttributes(sourcePath);
        ValidateDestinationParent(Path.GetDirectoryName(destinationPath));
        if (IsSameOrDescendant(destinationPath, sourcePath))
            throw new InvalidOperationException(Strings.Get("AFileOrFolderCannotBeCopiedIntoItself"));
        if (File.Exists(destinationPath) || Directory.Exists(destinationPath))
            throw new IOException($"Destination already exists: {destinationPath}");

        var stage = CreateStagingPath(destinationPath, operationId);
        if (File.Exists(stage) || Directory.Exists(stage))
            throw new IOException($"Copy staging path already exists: {stage}");
        try
        {
            if (isDirectory)
            {
                var before = CaptureDirectorySnapshot(sourcePath, cancellationToken);
                CopyDirectory(sourcePath, stage, cancellationToken);
                var after = CaptureDirectorySnapshot(sourcePath, cancellationToken);
                EnsureSourceUnchanged(before, after);
                EnsureDirectoryCopyComplete(after, CaptureDirectorySnapshot(stage, cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(stage, destinationPath);
            }
            else
            {
                var before = CaptureFileSnapshot(sourcePath);
                File.Copy(sourcePath, stage, overwrite: false);
                EnsureFileUnchanged(before, CaptureFileSnapshot(sourcePath));
                if (CaptureFileSnapshot(stage).Length != before.Length)
                    throw new IOException("File copy verification failed.");
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(stage, destinationPath);
            }
        }
        catch
        {
            // Only the staging copy is ours to clean. Never consume the source or a
            // final destination another process may have created during the copy.
            TryDelete(stage, isDirectory);
            throw;
        }
    }

    public static Task MoveAsync(
        string sourcePath,
        string destinationPath,
        bool isDirectory,
        CancellationToken cancellationToken = default,
        Guid? operationId = null,
        bool rejectNestedReparsePoints = false,
        Func<string, IRenameSource?>? openRenameSource = null)
    {
        return Task.Run(
            () => Move(sourcePath, destinationPath, isDirectory, cancellationToken, operationId,
                rejectNestedReparsePoints, openRenameSource),
            cancellationToken);
    }

    public static void Move(
        string sourcePath,
        string destinationPath,
        bool isDirectory,
        CancellationToken cancellationToken = default,
        Guid? operationId = null,
        bool rejectNestedReparsePoints = false,
        Func<string, IRenameSource?>? openRenameSource = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        sourcePath = Path.GetFullPath(sourcePath);
        destinationPath = Path.GetFullPath(destinationPath);
        ValidateDestinationParent(Path.GetDirectoryName(destinationPath));

        if (PathSafety.PathsEqual(sourcePath, destinationPath))
        {
            return;
        }

        if (isDirectory && IsSameOrDescendant(destinationPath, sourcePath))
        {
            throw new InvalidOperationException("A directory cannot be moved into itself.");
        }

        if (isDirectory)
        {
            if (!Directory.Exists(sourcePath))
            {
                throw new DirectoryNotFoundException($"Source directory does not exist: {sourcePath}");
            }
        }
        else if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Source file does not exist.", sourcePath);
        }

        GetNonReparseAttributes(sourcePath);

        if (File.Exists(destinationPath) || Directory.Exists(destinationPath))
        {
            throw new IOException($"Destination already exists: {destinationPath}");
        }

        var destinationDirectory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        if (AreSameVolume(sourcePath, destinationPath))
        {
            using var original = openRenameSource?.Invoke(sourcePath);
            void ValidateTree()
            {
                if (!isDirectory || !rejectNestedReparsePoints) return;
                // A rename bypasses the checks performed by the copy fallback.
                // Drain the traversal without building a snapshot for this fast path.
                foreach (var _ in EnumerateSafeDirectoryTree(sourcePath, cancellationToken))
                {
                }
                cancellationToken.ThrowIfCancellationRequested();
            }

            ValidateTree();
            try
            {
                if (isDirectory)
                {
                    Directory.Move(sourcePath, destinationPath);
                }
                else
                {
                    File.Move(sourcePath, destinationPath);
                }

                return;
            }
            catch (IOException exception) when (IsTransientLockViolation(exception))
            {
                // Never repeat a path-only rename after waiting: a new file can now occupy it.
                // Fail closed if the file system cannot provide a stable identity.
                if (original is null) throw;
                void ValidateRetry()
                {
                    // Do not rescan a directory while the source is still locked.
                    if (GetNonReparseAttributes(sourcePath).HasFlag(FileAttributes.Directory) != isDirectory)
                        throw new IOException(Strings.Get("MovePathsChanged"));
                    ValidateTree();
                    ValidateDestinationParent(destinationDirectory);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                for (var attempt = 1; attempt < DirectoryMoveRetryCount; attempt++)
                {
                    cancellationToken.WaitHandle.WaitOne(DirectoryMoveRetryDelay);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (original.TryRename(destinationPath, ValidateRetry)) return;
                }
                throw;
            }
            catch (IOException exception) when (exception.HResult != unchecked((int)0x80070005))
            {
                // A mount point can cross volumes even with matching drive letters.
                // Access denied and sharing violations must reach the caller before copying.
            }
        }

        CopyThenDelete(sourcePath, destinationPath, isDirectory, cancellationToken, operationId);
    }

    internal static void ValidateAuthorizedMove(string source, string target, bool isDirectory,
        CancellationToken cancellationToken)
    {
        ValidateDestinationParent(Path.GetDirectoryName(target));
        ValidateDestinationParent(Path.GetDirectoryName(source));
        var attributes = GetNonReparseAttributes(source);
        if (attributes.HasFlag(FileAttributes.Directory) != isDirectory || !IsMissing(target))
            throw new IOException(Strings.Get("MovePathsChanged"));

        if (isDirectory)
        {
            foreach (var _ in EnumerateSafeDirectoryTree(source, cancellationToken)) { }
        }
    }

    // File.Exists also returns false for access failures, which cannot prove a move completed.
    internal static bool IsMissing(string path)
    {
        try
        {
            File.GetAttributes(path);
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
    }

    internal static bool AreSameVolume(string pathA, string pathB)
    {
        var rootA = Path.GetPathRoot(PathSafety.GetComparisonPath(pathA));
        var rootB = Path.GetPathRoot(PathSafety.GetComparisonPath(pathB));
        if (string.IsNullOrEmpty(rootA) || string.IsNullOrEmpty(rootB))
        {
            return false;
        }

        return string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
    }

    internal static void CopyThenDelete(
        string sourcePath,
        string destinationPath,
        bool isDirectory,
        CancellationToken cancellationToken,
        Guid? operationId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        sourcePath = Path.GetFullPath(sourcePath);
        destinationPath = Path.GetFullPath(destinationPath);
        // This entry point is also used directly by recovery tests. Reject
        // unsupported device namespaces before copying or removing any entry.
        PathSafety.GetComparisonPath(sourcePath);
        PathSafety.GetComparisonPath(destinationPath);
        GetNonReparseAttributes(sourcePath);
        ValidateDestinationParent(Path.GetDirectoryName(destinationPath));

        if (isDirectory && IsSameOrDescendant(destinationPath, sourcePath))
        {
            throw new InvalidOperationException("A directory cannot be moved into itself.");
        }

        if (File.Exists(destinationPath) || Directory.Exists(destinationPath))
        {
            throw new IOException($"Destination already exists: {destinationPath}");
        }

        // Copy to a sibling staging path first. A direct copy exposes an incomplete file under
        // the final name and can leave that file behind when copying is interrupted.
        if (!isDirectory)
        {
            CopyFileThenDelete(sourcePath, destinationPath, cancellationToken, operationId);
            return;
        }

        var sourceSnapshot = CaptureDirectorySnapshot(sourcePath, cancellationToken);
        var stagingPath = CreateStagingPath(destinationPath, operationId);
        string? heldSourcePath = null;
        var sourceMovedToHolding = false;
        var destinationPromoted = false;
        try
        {
            CopyDirectory(sourcePath, stagingPath, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            var sourceAfterCopy = CaptureDirectorySnapshot(sourcePath, cancellationToken);
            EnsureSourceUnchanged(sourceSnapshot, sourceAfterCopy);
            EnsureDirectoryCopyComplete(sourceAfterCopy, CaptureDirectorySnapshot(stagingPath, cancellationToken));

            // Rename on the source volume first. New files created at the original path after
            // this point belong to a new directory and must never be consumed by this move.
            heldSourcePath = CreateHeldSourcePath(sourcePath, operationId);
            MoveDirectoryWithTransientLockRetry(
                sourcePath,
                heldSourcePath,
                cancellationToken);
            sourceMovedToHolding = true;

            var heldSourceSnapshot = CaptureDirectorySnapshot(heldSourcePath, cancellationToken);
            EnsureSourceUnchanged(sourceAfterCopy, heldSourceSnapshot);

            // Promotion is an atomic same-volume rename on the destination. The complete copy
            // becomes durable before any source entry is removed.
            Directory.Move(stagingPath, destinationPath);
            destinationPromoted = true;

            try
            {
                DeleteVerifiedSourceTree(heldSourcePath, heldSourceSnapshot);
            }
            catch (Exception exception)
            {
                // Deletion may have removed only part of the held tree. Keep any remaining
                // files in the holding path; returning a partial tree to the original name
                // would make it look like the move had failed before completing.
                throw new IOException(
                    $"Source cleanup failed after promotion. Recovery copy: {heldSourcePath}",
                    exception);
            }
        }
        catch
        {
            if (!destinationPromoted)
            {
                RestoreHeldSourceOrPreserveStaging(
                    sourcePath,
                    heldSourcePath,
                    stagingPath,
                    sourceMovedToHolding);
            }

            throw;
        }
    }

    private static void CopyFileThenDelete(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken,
        Guid? operationId)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceSnapshot = CaptureFileSnapshot(sourcePath);
        var stagingPath = CreateStagingPath(destinationPath, operationId);
        string? heldSourcePath = null;
        var sourceMovedToHolding = false;
        var destinationPromoted = false;
        try
        {
            File.Copy(sourcePath, stagingPath, overwrite: false);
            cancellationToken.ThrowIfCancellationRequested();

            var sourceAfterCopy = CaptureFileSnapshot(sourcePath);
            EnsureFileUnchanged(sourceSnapshot, sourceAfterCopy);
            if (CaptureFileSnapshot(stagingPath).Length != sourceAfterCopy.Length)
            {
                throw new IOException("File copy verification failed. The source was preserved.");
            }

            heldSourcePath = CreateHeldSourcePath(sourcePath, operationId);
            MoveFileWithTransientLockRetry(sourcePath, heldSourcePath, cancellationToken);
            sourceMovedToHolding = true;
            EnsureFileUnchanged(sourceAfterCopy, CaptureFileSnapshot(heldSourcePath));

            // Same-volume promotion makes the complete copy visible under the final name.
            File.Move(stagingPath, destinationPath);
            destinationPromoted = true;

            var sourceAttributes = CaptureAttributes(heldSourcePath, isDirectory: false);
            try
            {
                ClearReadOnlyAttributes(heldSourcePath, isDirectory: false);
                File.Delete(heldSourcePath);
            }
            catch
            {
                RestoreAttributes(sourceAttributes);
                throw;
            }
        }
        catch
        {
            var sourceRestored = !sourceMovedToHolding
                || (heldSourcePath is not null
                    && TryMoveBack(heldSourcePath, sourcePath, isDirectory: false));
            if (sourceRestored)
            {
                TryDelete(stagingPath, isDirectory: false);
                if (destinationPromoted)
                {
                    TryDelete(destinationPath, isDirectory: false);
                }
            }

            // If the original path was occupied meanwhile, preserve both recovery copies.
            throw;
        }
    }

    private static FileSnapshot CaptureFileSnapshot(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new FileNotFoundException("Source file does not exist.", path);
        }

        return new FileSnapshot(info.Length, info.LastWriteTimeUtc);
    }

    private static void EnsureFileUnchanged(FileSnapshot before, FileSnapshot after)
    {
        if (before != after)
        {
            throw new IOException("Source file changed while it was being moved. The source was preserved.");
        }
    }

    private static void MoveFileWithTransientLockRetry(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(sourcePath, destinationPath);
                return;
            }
            catch (IOException exception) when (
                attempt < DirectoryMoveRetryCount
                && IsTransientLockViolation(exception))
            {
                if (cancellationToken.WaitHandle.WaitOne(DirectoryMoveRetryDelay))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
    }

    internal static string CreateStagingPath(string destinationPath, Guid? operationId = null)
    {
        var directory = Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidOperationException("Destination directory is unavailable.");
        return Path.Combine(directory, CreateRecoveryFileName(destinationPath, operationId, ".tmp"));
    }

    internal static string CreateHeldSourcePath(string sourcePath, Guid? operationId = null)
    {
        var directory = Path.GetDirectoryName(sourcePath)
            ?? throw new InvalidOperationException("Source directory is unavailable.");
        return Path.Combine(directory, CreateRecoveryFileName(sourcePath, operationId, ".moving"));
    }

    private static string CreateRecoveryFileName(string path, Guid? operationId, string suffix)
    {
        var id = operationId ?? Guid.NewGuid();
        var legacyName = $".{Path.GetFileName(path)}.witchdrawer-{id:N}{suffix}";
        // Keep valid legacy names so journals from earlier versions still resolve.
        // Oversized names could never have been created on the supported Windows volumes.
        return legacyName.Length <= 255 ? legacyName : $".witchdrawer-{id:N}{suffix}";
    }

    private static void MoveDirectoryWithTransientLockRetry(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Directory.Move(sourcePath, destinationPath);
                return;
            }
            catch (IOException exception) when (
                attempt < DirectoryMoveRetryCount
                && IsTransientLockViolation(exception))
            {
                if (cancellationToken.WaitHandle.WaitOne(DirectoryMoveRetryDelay))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
    }

    private static bool IsTransientLockViolation(IOException exception)
    {
        var errorCode = exception.HResult & 0xFFFF;
        return errorCode is ErrorSharingViolation or ErrorLockViolation;
    }

    private static void CopyDirectory(string sourceDir, string destinationDir, CancellationToken cancellationToken)
    {
        var attributes = GetNonReparseAttributes(sourceDir);
        var lastWriteTimeUtc = Directory.GetLastWriteTimeUtc(sourceDir);
        Directory.CreateDirectory(destinationDir);

        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(destinationDir, Path.GetFileName(entry));
            if ((GetNonReparseAttributes(entry) & FileAttributes.Directory) != 0)
                CopyDirectory(entry, target, cancellationToken);
            else
                File.Copy(entry, target, overwrite: false);
        }

        // Creating children changes the directory timestamp. Apply the metadata
        // after population so the destination also stays writable while copying.
        Directory.SetLastWriteTimeUtc(destinationDir, lastWriteTimeUtc);
        var destinationAttributes = attributes & CopyableDirectoryAttributes;
        if (destinationAttributes != 0)
            File.SetAttributes(destinationDir, destinationAttributes);
    }

    private static IEnumerable<(string Path, FileAttributes Attributes)> EnumerateSafeDirectoryTree(
        string rootPath, CancellationToken cancellationToken)
    {
        var directories = new Stack<string>();
        directories.Push(rootPath);
        while (directories.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = GetNonReparseAttributes(entry);
                if ((attributes & FileAttributes.Directory) != 0)
                    directories.Push(entry);

                yield return (entry, attributes);
            }
        }
    }

    private static DirectorySnapshot CaptureDirectorySnapshot(
        string rootPath,
        CancellationToken cancellationToken)
    {
        GetNonReparseAttributes(rootPath);
        var files = new Dictionary<string, FileSnapshot>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (entry, attributes) in EnumerateSafeDirectoryTree(rootPath, cancellationToken))
        {
            var relativePath = Path.GetRelativePath(rootPath, entry);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                directories.Add(relativePath);
                continue;
            }

            var fileInfo = new FileInfo(entry);
            files.Add(
                relativePath,
                new FileSnapshot(fileInfo.Length, fileInfo.LastWriteTimeUtc));
        }

        return new DirectorySnapshot(files, directories);
    }

    private static void EnsureSourceUnchanged(DirectorySnapshot before, DirectorySnapshot after)
    {
        if (!before.Directories.SetEquals(after.Directories)
            || before.Files.Count != after.Files.Count
            || before.Files.Any(pair =>
                !after.Files.TryGetValue(pair.Key, out var current)
                || current != pair.Value))
        {
            throw new IOException(
                "Source directory changed while it was being moved. No source files were deleted.");
        }
    }

    private static void EnsureDirectoryCopyComplete(DirectorySnapshot source, DirectorySnapshot copy)
    {
        if (!source.Directories.SetEquals(copy.Directories)
            || source.Files.Count != copy.Files.Count
            || source.Files.Any(pair =>
                !copy.Files.TryGetValue(pair.Key, out var copied)
                || copied.Length != pair.Value.Length))
        {
            throw new IOException(
                "Directory copy verification failed. No source files were deleted.");
        }
    }

    private static void DeleteVerifiedSourceTree(string rootPath, DirectorySnapshot snapshot)
    {
        foreach (var pair in snapshot.Files)
        {
            var filePath = Path.Combine(rootPath, pair.Key);
            var fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists
                || fileInfo.Length != pair.Value.Length
                || fileInfo.LastWriteTimeUtc != pair.Value.LastWriteTimeUtc)
            {
                throw new IOException($"Source file changed while it was being moved: {filePath}");
            }

            ClearReadOnlyAttribute(filePath);
            File.Delete(filePath);
        }

        foreach (var relativePath in snapshot.Directories.OrderByDescending(GetPathDepth))
        {
            var directoryPath = Path.Combine(rootPath, relativePath);
            ClearReadOnlyAttribute(directoryPath);
            Directory.Delete(directoryPath, recursive: false);
        }

        ClearReadOnlyAttribute(rootPath);
        Directory.Delete(rootPath, recursive: false);
    }

    private static int GetPathDepth(string path)
    {
        return path.Count(character =>
            character == Path.DirectorySeparatorChar
            || character == Path.AltDirectorySeparatorChar);
    }

    private sealed record FileSnapshot(long Length, DateTime LastWriteTimeUtc);

    private sealed record DirectorySnapshot(
        IReadOnlyDictionary<string, FileSnapshot> Files,
        HashSet<string> Directories);

    internal static bool RestoreHeldSourceOrPreserveStaging(
        string sourcePath,
        string? heldSourcePath,
        string stagingPath,
        bool sourceMovedToHolding)
    {
        var sourceRestored = !sourceMovedToHolding;
        if (sourceMovedToHolding
            && !string.IsNullOrWhiteSpace(heldSourcePath)
            && Directory.Exists(heldSourcePath))
        {
            sourceRestored = TryMoveBack(heldSourcePath, sourcePath, isDirectory: true);
        }

        // If the held source cannot be returned (for example another process recreated the
        // original path), keep the verified staging copy as a second recovery path. Never
        // clean both locations when neither copy is available at the original path.
        if (sourceRestored)
        {
            TryDelete(stagingPath, isDirectory: true);
        }

        return sourceRestored;
    }

    private static bool IsSameOrDescendant(string candidate, string ancestor)
        => PathSafety.IsSameOrDescendant(candidate, ancestor);

    private static void ValidateDestinationParent(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("Destination directory is unavailable.");
        }

        var current = Path.GetFullPath(directory);
        while (!Directory.Exists(current))
        {
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            current = parent;
        }

        while (!string.IsNullOrEmpty(current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Destination path contains an unsupported reparse point: {current}");
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }
    }

    private static FileAttributes GetNonReparseAttributes(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Reparse points are not supported: {path}");
        }

        return attributes;
    }

    private static Dictionary<string, FileAttributes> CaptureAttributes(string path, bool isDirectory)
    {
        var entries = isDirectory
            ? Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories).Prepend(path)
            : new[] { path };
        return entries
            .Where(entry => (File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0)
            .ToDictionary(entry => entry, File.GetAttributes, StringComparer.OrdinalIgnoreCase);
    }

    private static void ClearReadOnlyAttributes(string path, bool isDirectory)
    {
        if (!isDirectory)
        {
            ClearReadOnlyAttribute(path);
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories).Prepend(path))
        {
            ClearReadOnlyAttribute(entry);
        }
    }

    private static void ClearReadOnlyAttribute(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly)
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
    }

    private static void RestoreAttributes(Dictionary<string, FileAttributes> attributes)
    {
        foreach (var pair in attributes)
        {
            RestoreAttribute(pair.Key, pair.Value);
        }
    }

    private static void RestoreAttribute(string path, FileAttributes attributes)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                File.SetAttributes(path, attributes);
            }
        }
        catch
        {
        }
    }

    private static bool TryMoveBack(string source, string destination, bool isDirectory)
    {
        try
        {
            if (isDirectory)
            {
                if (Directory.Exists(source) && !Directory.Exists(destination) && !File.Exists(destination))
                {
                    Directory.Move(source, destination);
                    return true;
                }
            }
            else if (File.Exists(source) && !File.Exists(destination) && !Directory.Exists(destination))
            {
                File.Move(source, destination);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static void TryDelete(string path, bool isDirectory)
    {
        try
        {
            if (isDirectory)
            {
                if (Directory.Exists(path))
                {
                    ClearReadOnlyAttributes(path, isDirectory: true);
                    Directory.Delete(path, recursive: true);
                }
            }
            else if (File.Exists(path))
            {
                ClearReadOnlyAttribute(path);
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    internal static void DeleteRecoveryArtifact(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            if (Directory.Exists(path))
            {
                GetNonReparseAttributes(path);
                ClearReadOnlyAttributes(path, isDirectory: true);
                Directory.Delete(path, recursive: true);
            }
        }
        else if (File.Exists(path))
        {
            GetNonReparseAttributes(path);
            ClearReadOnlyAttribute(path);
            File.Delete(path);
        }
    }
}
