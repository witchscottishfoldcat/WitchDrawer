using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Storage;
using WitchDrawer.Core.Plugins;

namespace WitchDrawer.Core.Services;

/// <summary>
/// 数据目录迁移：把数据库、收纳盒文件与日志整体复制到新目录，
/// 成功后写入引导配置，应用下次启动时使用新目录。
/// </summary>
public sealed class DataStorageMigrationService
{
    private readonly AppPaths _paths;
    private readonly DrawerRepository _repository;
    private readonly StorageLocationStore _locationStore;
    private readonly Action<string> _prepareTargetParent;

    public DataStorageMigrationService(
        AppPaths paths,
        DrawerRepository repository,
        StorageLocationStore locationStore)
        : this(paths, repository, locationStore, directory => Directory.CreateDirectory(directory))
    {
    }

    internal DataStorageMigrationService(
        AppPaths paths,
        DrawerRepository repository,
        StorageLocationStore locationStore,
        Action<string> prepareTargetParent)
    {
        _paths = paths;
        _repository = repository;
        _locationStore = locationStore;
        _prepareTargetParent = prepareTargetParent;
    }

    /// <summary>
    /// 当前生效的数据根目录。
    /// </summary>
    public string CurrentRootDirectory => _paths.RootDirectory;

    /// <summary>
    /// 将当前数据目录整体迁移到 <paramref name="targetRootDirectory"/>。
    /// 目标目录必须为空（或不存在），且不能位于当前数据目录内部。
    /// 文件先落在临时目录，数据库通过 SQLite 备份生成一致快照，再一次性改名到位。
    /// 提升前失败可重试；提升后若引导配置未写完，下次启动根据迁移标记完成切换。
    /// 旧目录保留作为备份，由用户自行清理。
    /// </summary>
    public Task<AppPaths> MigrateAsync(
        string targetRootDirectory,
        CancellationToken cancellationToken = default)
        // Directory preparation, lock acquisition and writable-path probes can all block.
        // Move the entire sequence off the calling WPF thread before touching the disk.
        => Task.Run(() => MigrateCoreAsync(targetRootDirectory, cancellationToken), cancellationToken);

    private async Task<AppPaths> MigrateCoreAsync(
        string targetRootDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(targetRootDirectory);

        var sourceRoot = Path.GetFullPath(_paths.RootDirectory);
        var targetRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRootDirectory.Trim()));

        if (PathSafety.PathsEqual(sourceRoot, targetRoot))
        {
            throw new InvalidOperationException(Strings.Get("TheDestinationIsAlreadyTheCurrentDataFolderNo"));
        }

        if (PathSafety.IsSameOrDescendant(targetRoot, sourceRoot))
        {
            throw new InvalidOperationException(Strings.Get("TheDestinationCannotBeInsideTheCurrentDataFolder"));
        }

        var targetParent = Path.GetDirectoryName(targetRoot)
            ?? throw new InvalidOperationException(Strings.Get("TheDestinationSParentFolderIsUnavailable"));
        _prepareTargetParent(targetParent);
        var lockPath = targetRoot + ".migration.lock";
        var tempRoot = targetRoot + $".tmp-migrating-{Guid.NewGuid():N}";
        var migrationId = Guid.NewGuid();
        var targetPromoted = false;

        await using var migrationLock = await AcquireMigrationLockAsync(lockPath, cancellationToken);
        using var pluginMigration = await PluginStorageCoordinator.BeginMigrationAsync(sourceRoot, targetRoot, cancellationToken);
        try
        {
            if (Directory.Exists(targetRoot))
            {
                EnsureNoReparsePoint(targetRoot);
            }

            if (Directory.Exists(targetRoot) && Directory.EnumerateFileSystemEntries(targetRoot).Any())
            {
                throw new InvalidOperationException(
                    Strings.Get("TheDestinationIsNotEmptyChooseAnEmptyFolder"));
            }

            // 每次迁移使用独占 staging，避免清理或提升另一进程的临时目录。
            var tempPaths = new AppPaths(tempRoot);
            tempPaths.EnsureCreatedAndWritable();
            DirectorySnapshot? boxesBeforeCopy = null;

            await _repository.CopyConsistentDatabaseAsync(
                tempPaths.DatabasePath,
                () =>
                {
                    boxesBeforeCopy = CaptureDirectorySnapshot(_paths.BoxesDirectory, cancellationToken);
                    CopyDirectory(sourceRoot, tempRoot, cancellationToken, isRoot: true);
                    EnsureMatchingSnapshot(
                        boxesBeforeCopy,
                        CaptureDirectorySnapshot(tempPaths.BoxesDirectory, cancellationToken),
                        compareWriteTimes: false);
                    return Task.CompletedTask;
                },
                () =>
                {
                    EnsureMatchingSnapshot(
                        boxesBeforeCopy ?? throw new InvalidOperationException(Strings.Get("TheMigrationFileSnapshotIsUnavailable")),
                        CaptureDirectorySnapshot(_paths.BoxesDirectory, cancellationToken),
                        compareWriteTimes: true);
                    return Task.CompletedTask;
                },
                () =>
                {
                    if (!File.Exists(tempPaths.DatabasePath))
                    {
                        throw new InvalidOperationException(Strings.Get("MigrationFailedTheDatabaseCouldNotBeCopiedTo"));
                    }

                    File.WriteAllText(
                        Path.Combine(tempRoot, StorageLocationStore.MigrationMarkerFileName),
                        migrationId.ToString("N"));
                    _locationStore.SaveMigrationIntent(targetRoot, migrationId);
                    PromoteStagedDirectory(tempRoot, targetRoot);
                    targetPromoted = true;
                    pluginMigration.Promote();
                    _repository.MarkMigrationPromoted();
                    try
                    {
                        _locationStore.SaveConfiguredDirectory(targetRoot);
                        _locationStore.ClearMigrationIntent(migrationId);
                        StorageLocationStore.TryDeleteMigrationMarker(targetRoot);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // The durable intent selects the promoted snapshot on restart.
                        // Keep it and commit the old database's write barrier.
                    }
                    return Task.CompletedTask;
                },
                cancellationToken, targetRoot);
        }
        catch
        {
            TryDeleteDirectory(tempRoot);
            if (!targetPromoted)
            {
                _locationStore.ClearMigrationIntent(migrationId);
            }
            throw;
        }

        return new AppPaths(targetRoot);
    }

    private static async Task<FileStream> AcquireMigrationLockAsync(
        string lockPath,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return OpenMigrationLock(lockPath);
            }
            catch (FileNotFoundException)
            {
                // The previous owner released the lock between the two opens.
            }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
            {
                // Only sharing/lock violations can be resolved by waiting. Invalid
                // names, missing parents and other permanent I/O failures must surface.
                await Task.Delay(50, cancellationToken);
            }
        }
    }

    private static FileStream OpenMigrationLock(string lockPath)
    {
        try
        {
            return new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) is 80 or 183)
        {
            // Only a successful CreateNew grants ownership of cleanup. Never
            // truncate or delete an existing sibling, even on migration failure.
            return new FileStream(lockPath, FileMode.Open, FileAccess.Read,
                FileShare.None, 1, FileOptions.Asynchronous);
        }
    }

    private static void CopyDirectory(
        string sourceDirectory,
        string targetDirectory,
        CancellationToken cancellationToken,
        bool isRoot = false)
    {
        EnsureNoReparsePoint(sourceDirectory);
        Directory.CreateDirectory(targetDirectory);

        foreach (var directory in Directory.EnumerateDirectories(sourceDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoReparsePoint(directory);
            var name = Path.GetFileName(directory);
            CopyDirectory(directory, Path.Combine(targetDirectory, name), cancellationToken);
        }

        foreach (var file in Directory.EnumerateFiles(sourceDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoReparsePoint(file);
            var name = Path.GetFileName(file);
            // 引导配置只应保留在默认目录，不随数据复制到新目录。
            if (isRoot && string.Equals(name, StorageLocationStore.ConfigFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // SQLite's backup API writes a consistent database snapshot after other files
            // have been copied. WAL and SHM are live sidecars, never migration payloads.
            if (isRoot && (string.Equals(name, AppPaths.DatabaseFileName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, AppPaths.DatabaseFileName + "-wal", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, AppPaths.DatabaseFileName + "-shm", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            File.Copy(file, Path.Combine(targetDirectory, name), overwrite: false);
        }
    }

    private static void EnsureNoReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException(Strings.Format("MigrationDoesNotSupportLinksOrOtherReparsePoints", path));
        }
    }

    private static DirectorySnapshot CaptureDirectorySnapshot(
        string root,
        CancellationToken cancellationToken)
    {
        EnsureNoReparsePoint(root);
        var files = new Dictionary<string, FileSnapshot>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoReparsePoint(entry);
            var relativePath = Path.GetRelativePath(root, entry);
            if (Directory.Exists(entry))
            {
                directories.Add(relativePath);
            }
            else
            {
                var info = new FileInfo(entry);
                files.Add(relativePath, new FileSnapshot(info.Length, info.LastWriteTimeUtc));
            }
        }

        return new DirectorySnapshot(files, directories);
    }

    private static void EnsureMatchingSnapshot(
        DirectorySnapshot expected,
        DirectorySnapshot actual,
        bool compareWriteTimes)
    {
        if (!expected.Directories.SetEquals(actual.Directories)
            || expected.Files.Count != actual.Files.Count
            || expected.Files.Any(pair =>
                !actual.Files.TryGetValue(pair.Key, out var current)
                || pair.Value.Length != current.Length
                || (compareWriteTimes && pair.Value.LastWriteTimeUtc != current.LastWriteTimeUtc)))
        {
            throw new IOException(Strings.Get("BoxFilesChangedDuringMigrationTheDestinationWasNot"));
        }
    }

    private sealed record FileSnapshot(long Length, DateTime LastWriteTimeUtc);
    private sealed record DirectorySnapshot(
        IReadOnlyDictionary<string, FileSnapshot> Files,
        HashSet<string> Directories);

    internal static void PromoteStagedDirectory(string tempRoot, string targetRoot)
    {
        if (Directory.Exists(targetRoot))
        {
            EnsureNoReparsePoint(targetRoot);
            if (Directory.EnumerateFileSystemEntries(targetRoot).Any())
            {
                throw new InvalidOperationException(
                    "The migration target changed while data was being copied. Existing files were preserved.");
            }

            // Never recursively delete a user-selected target. A file can arrive after the
            // emptiness check; non-recursive deletion then fails safely instead of erasing it.
            Directory.Delete(targetRoot, recursive: false);
        }

        Directory.Move(tempRoot, targetRoot);
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // 尽力清理；残留由下次迁移的开头清理兜底。
        }
    }
}
