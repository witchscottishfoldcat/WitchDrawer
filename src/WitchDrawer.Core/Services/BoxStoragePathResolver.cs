using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Services;

/// <summary>Only the configured data directory and box ID determine where stored files belong.</summary>
internal sealed class BoxStoragePathResolver(AppPaths paths)
{
    internal string ExpectedPath(Guid boxId) => Path.Combine(paths.BoxesDirectory, boxId.ToString("N"));

    internal string Resolve(Box box) => Resolve(box.Id, box.StoragePath);

    private string Resolve(Guid boxId, string? recordedPath)
    {
        var root = ExpectedPath(boxId);
        if (recordedPath is not null && !PathSafety.PathsEqual(recordedPath, root))
            throw new InvalidOperationException(Strings.Get("BoxStorageMismatch"));

        PathSafety.EnsureChildPath(paths.BoxesDirectory, root);
        return root;
    }

    internal string EnsureDirectory(Box box) => EnsureDirectory(box.Id, box.StoragePath);

    internal string EnsureDirectory(Guid boxId, string? recordedPath = null)
    {
        var root = Resolve(boxId, recordedPath);
        Directory.CreateDirectory(root);
        return root;
    }

    internal void ValidateItem(Guid boxId, string path)
        => PathSafety.EnsureChildPath(Resolve(boxId, null), path);

    internal void ValidateImportSource(string sourcePath)
    {
        var comparisonSource = PathSafety.GetComparisonPath(sourcePath);
        // Reject aliases too: a normal-looking file under a junction could be our database.
        for (var current = sourcePath; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                PathSafety.EnsureNoReparsePoints(current);
            }
        }

        var bootstrap = StorageLocationStore.ForCurrentUser().FilePath;
        var protectedPaths = new[]
        {
            paths.BoxesDirectory, paths.LogsDirectory, paths.DatabasePath,
            Path.Combine(paths.RootDirectory, AppPaths.PluginsDirectoryName),
            paths.DatabasePath + "-wal", paths.DatabasePath + "-shm", paths.DatabasePath + "-journal",
            Path.Combine(paths.RootDirectory, StorageLocationStore.ConfigFileName), bootstrap,
            Path.Combine(paths.RootDirectory, StorageLocationStore.MigrationMarkerFileName)
        };
        var isDirectory = Directory.Exists(sourcePath);
        if (protectedPaths.Any(path => PathSafety.IsSameOrDescendant(sourcePath, path)
                || (isDirectory && PathSafety.IsSameOrDescendant(path, sourcePath)))
            || comparisonSource.StartsWith(PathSafety.GetComparisonPath(bootstrap) + ".", StringComparison.OrdinalIgnoreCase)
            || comparisonSource.StartsWith(PathSafety.GetComparisonPath(Path.Combine(paths.RootDirectory, StorageLocationStore.ConfigFileName)) + ".",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(Strings.Get("WitchDrawerDataFilesAndStoredFilesCannotBeImported"));
        }
    }
}
