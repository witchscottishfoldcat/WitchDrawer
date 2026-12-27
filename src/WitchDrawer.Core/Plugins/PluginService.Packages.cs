using System.IO.Compression;
using System.Security.Cryptography;

namespace WitchDrawer.Core.Plugins;

public sealed partial class PluginService
{
    public Task<PluginPackagePreview> PreviewPackageAsync(string packagePath, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            using var file = OpenPackage(packagePath);
            var hash = Convert.ToHexString(SHA256.HashData(file));
            file.Position = 0;
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            return new PluginPackagePreview(ReadManifest(zip), hash);
        }, cancellationToken);

    private static FileStream OpenPackage(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > PluginValidation.MaxPackageBytes) { stream.Dispose(); throw new InvalidDataException("Oversized package."); }
        return stream;
    }

    private static PluginManifest ReadManifest(ZipArchive zip)
    {
        if (zip.Entries.Count > PluginValidation.MaxFiles) throw new InvalidDataException("Too many package entries.");
        var entries = zip.Entries.Where(e => e.FullName == "plugin.json").ToArray();
        if (entries.Length != 1 || entries[0].Length > 32768) throw new InvalidDataException("Package requires one root plugin.json.");
        using var input = entries[0].Open();
        using var output = new MemoryStream();
        CopyBounded(input, output, 32768, CancellationToken.None);
        var manifest = Deserialize<PluginManifest>(output.ToArray());
        PluginValidation.Validate(manifest);
        return manifest;
    }

    private Dictionary<string, string> Extract(ZipArchive zip, string directory, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isDirectory = entry.FullName.EndsWith('/');
            var relative = PluginValidation.NormalizeRelativePath(isDirectory ? entry.FullName[..^1] : entry.FullName);
            if (!seen.Add(relative) || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000
                || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Duplicate paths or links are not allowed in packages.");
            if (Path.GetFileName(relative).Equals("WitchDrawer.PluginSdk.dll", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Packages must use the host PluginSdk assembly.");
            var target = PackageFile(directory, relative);
            if (isDirectory) { EnsureSafeDirectory(target); continue; }
            expanded = checked(expanded + entry.Length);
            if (expanded > PluginValidation.MaxExpandedBytes) throw new InvalidDataException("Oversized expanded package.");
            EnsureSafeDirectory(Path.GetDirectoryName(target)!);
            using (var input = entry.Open())
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                CopyBounded(input, output, entry.Length, cancellationToken);
            using var file = File.OpenRead(target);
            files.Add(relative, Convert.ToHexString(SHA256.HashData(file)));
        }
        return files;
    }

    private static void CopyBounded(Stream input, Stream output, long limit, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long count = 0;
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            count += read;
            if (count > limit) throw new InvalidDataException("Package exceeds its size limit.");
            output.Write(buffer, 0, read);
        }
    }

    private string PackageDirectory(string id, string generation)
    {
        PluginValidation.ValidateId(id);
        if (!Guid.TryParseExact(generation, "N", out _)) throw new InvalidDataException("Invalid package generation.");
        return Path.Combine(_root, "packages", id, generation);
    }

    private static string PackageFile(string directory, string relative)
    {
        PluginValidation.NormalizeRelativePath(relative);
        var path = Path.GetFullPath(Path.Combine(directory, relative));
        if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Package path escapes its directory.");
        return path;
    }

    private void EnsureSafeDirectory(string directory)
    {
        EnsureInsideRoot(directory);
        EnsureNoReparsePoints(directory);
        Directory.CreateDirectory(directory);
        EnsureNoReparsePoints(directory);
    }

    private void EnsureInsideRoot(string path)
    {
        var full = Path.GetFullPath(path);
        if (full != _root && !full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Plugin operation escapes its storage directory.");
    }

    private static void EnsureNoReparsePoints(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Plugin storage cannot contain links or reparse points.");
    }

    private void TryDeletePackage(InstalledPlugin plugin) => TryDeleteDirectory(PackageDirectory(plugin.Manifest.Id, plugin.Generation));
    private void TryDeleteDirectory(string directory)
    {
        EnsureInsideRoot(directory);
        try
        {
            if (!Directory.Exists(directory)) return;
            EnsureNoReparsePoints(directory);
            // Do not recurse through links introduced after installation.
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                EnsureNoReparsePoints(entry);
                if (Directory.Exists(entry)) TryDeleteDirectory(entry);
                else File.Delete(entry);
            }
            Directory.Delete(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { _logger.Error(exception, "Plugin package cleanup deferred until the next management visit."); }
    }
}
