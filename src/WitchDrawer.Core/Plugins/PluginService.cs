using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using WitchDrawer.Core.Logging;

namespace WitchDrawer.Core.Plugins;

public sealed record PluginPackagePreview(PluginManifest Manifest, string Sha256);
public sealed record PluginCatalogResult(PluginCatalog Catalog, bool Offline);

/// <summary>Owns all package/cache/state I/O. No network traffic until explicitly requested.</summary>
public sealed partial class PluginService : IDisposable
{
    private const int MaxStateBytes = 8 * 1024 * 1024;
    private const int MaxInstalledPlugins = 1000;
    // Bound the growth from the enabled flag and the six numeric layout fields.
    private const int LifecycleBytesPerPlugin = 160;
    private static readonly JsonSerializerOptions CompactStateJson = new(PluginJson.Options) { WriteIndented = false };
    public const string CatalogUrl = "https://raw.githubusercontent.com/witchscottishfoldcat/WitchDrawer.Plugins/main/plugins/catalog.json";
    public const string SubmissionUrl = "https://github.com/witchscottishfoldcat/WitchDrawer.Plugins/issues/new?template=plugin-submission.yml";
    private readonly PluginStorageCoordinator _storage;
    private string _root => _storage.Directory;
    private readonly string _bundledCatalog;
    private readonly Version _hostVersion;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly IAppLogger _logger;
    private readonly TimeSpan _downloadTimeout;
    private readonly TimeSpan _downloadIdleTimeout;
    private string StatePath => Path.Combine(_root, "installed.json");
    private string CachePath => Path.Combine(_root, "catalog.json");

    public PluginService(AppPaths paths, Version hostVersion, string bundledCatalog,
        IAppLogger? logger = null, HttpClient? http = null)
    {
        _storage = PluginStorageCoordinator.ForDataDirectory(paths.RootDirectory);
        _bundledCatalog = bundledCatalog;
        _hostVersion = hostVersion;
        _logger = logger ?? NullAppLogger.Instance;
        _ownsHttp = http is null;
        _http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        _downloadTimeout = _http.Timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromMinutes(5) : _http.Timeout;
        _downloadIdleTimeout = TimeSpan.FromSeconds(30);
        if (_ownsHttp) _http.DefaultRequestHeaders.UserAgent.ParseAdd("WitchDrawer-Plugins/1.0");
    }

    public bool IsCompatible(PluginManifest manifest) => PluginValidation.IsCompatible(manifest, _hostVersion);

    public async Task<IReadOnlyList<InstalledPlugin>> GetInstalledAsync(CancellationToken cancellationToken = default)
    {
        using var storage = await _storage.EnterAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run<IReadOnlyList<InstalledPlugin>>(() => ReadState().Plugins, cancellationToken).ConfigureAwait(false);
    }

    public async Task<InstalledPlugin> InstallFromCatalogAsync(PluginCatalogEntry entry, CancellationToken cancellationToken = default)
    {
        PluginValidation.Validate(new PluginCatalog { Plugins = [entry] });
        if (!IsCompatible(entry.Plugin)) throw new InvalidDataException("Incompatible plugin.");
        var bytes = await DownloadAsync(PluginValidation.RequireHttps(entry.PackageUrl), PluginValidation.MaxPackageBytes, true, cancellationToken).ConfigureAwait(false);
        return await InstallBytesAsync(bytes, entry.Sha256, entry.Plugin, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The caller obtains explicit trust confirmation for local packages and supplies the preview hash.</summary>
    public async Task<InstalledPlugin> InstallLocalAsync(string packagePath, string previewHash, CancellationToken cancellationToken = default)
    {
        PluginValidation.ValidateHash(previewHash);
        var bytes = await Task.Run(() =>
        {
            using var file = OpenPackage(packagePath);
            using var output = new MemoryStream();
            file.CopyTo(output);
            return output.ToArray();
        }, cancellationToken).ConfigureAwait(false);
        return await InstallBytesAsync(bytes, previewHash, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<InstalledPlugin> InstallBytesAsync(byte[] bytes, string hash, PluginManifest? expected, CancellationToken cancellationToken)
    {
        using var storage = await _storage.EnterAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytes.Length > PluginValidation.MaxPackageBytes || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Package SHA-256 mismatch.");
            using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var manifest = ReadManifest(zip);
            if (!IsCompatible(manifest)) throw new InvalidDataException("Incompatible plugin.");
            if (expected is not null && JsonSerializer.Serialize(manifest, PluginJson.Options) != JsonSerializer.Serialize(expected, PluginJson.Options))
                throw new InvalidDataException("Package manifest does not match the reviewed catalog.");
            var state = ReadState();
            var old = state.Plugins.Find(p => p.Manifest.Id == manifest.Id);
            if (old?.Enabled == true) throw new InvalidOperationException("Disable the plugin before updating it.");
            if (old is not null && PluginValidation.ParseVersion(manifest.Version) <= PluginValidation.ParseVersion(old.Manifest.Version))
                throw new InvalidDataException("Plugin updates must increase the version.");
            var generation = Guid.NewGuid().ToString("N");
            var directory = PackageDirectory(manifest.Id, generation);
            EnsureSafeDirectory(directory);
            try
            {
                var files = Extract(zip, directory, cancellationToken);
                if (!files.ContainsKey(manifest.EntryAssembly)) throw new InvalidDataException("Entry assembly is missing.");
                var installed = new InstalledPlugin
                {
                    Manifest = manifest, Generation = generation, Sha256 = hash, Files = files,
                    Settings = old?.Settings ?? [], Left = old?.Left, Top = old?.Top,
                    Width = old?.Width, Height = old?.Height,
                    LeftPixels = old?.LeftPixels, TopPixels = old?.TopPixels
                };
                var plugins = state.Plugins.Where(p => p.Manifest.Id != manifest.Id).Append(installed).ToList();
                cancellationToken.ThrowIfCancellationRequested();
                WriteState(state with { Plugins = plugins }, reserveLifecycleSpace: true);
                if (old is not null) TryDeletePackage(old);
                return installed;
            }
            catch
            {
                TryDeleteDirectory(directory);
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UninstallAsync(string id, CancellationToken cancellationToken = default)
    {
        PluginValidation.ValidateId(id);
        using var storage = await _storage.EnterAsync(cancellationToken).ConfigureAwait(false);
        await Task.Run(() =>
        {
            var state = ReadState();
            var old = state.Plugins.Find(p => p.Manifest.Id == id);
            if (old is null) return;
            if (old.Enabled) throw new InvalidOperationException("Disable the plugin before uninstalling it.");
            WriteState(state with { Plugins = state.Plugins.Where(p => p.Manifest.Id != id).ToList() });
            TryDeletePackage(old);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> VerifyInstalledAsync(InstalledPlugin plugin, CancellationToken cancellationToken = default)
    {
        using var storage = await _storage.EnterAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            PluginValidation.Validate(plugin.Manifest);
            var directory = PackageDirectory(plugin.Manifest.Id, plugin.Generation);
            if (!IsCompatible(plugin.Manifest)) throw new InvalidDataException("Incompatible plugin.");
            if (plugin.Files.Count == 0 || plugin.Files.Count > PluginValidation.MaxFiles || !plugin.Files.ContainsKey(plugin.Manifest.EntryAssembly))
                throw new InvalidDataException("Invalid installed package index.");
            foreach (var (relative, expected) in plugin.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PluginValidation.ValidateHash(expected);
                var path = PackageFile(directory, relative);
                EnsureNoReparsePoints(path);
                using var file = File.OpenRead(path);
                if (file.Length > PluginValidation.MaxExpandedBytes || !Convert.ToHexString(SHA256.HashData(file)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Installed plugin was modified; reinstall it.");
            }
            var manifest = Deserialize<PluginManifest>(File.ReadAllBytes(Path.Combine(directory, "plugin.json")));
            if (JsonSerializer.Serialize(manifest, PluginJson.Options) != JsonSerializer.Serialize(plugin.Manifest, PluginJson.Options))
                throw new InvalidDataException("Installed manifest was modified.");
            return PackageFile(directory, plugin.Manifest.EntryAssembly);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Old DLLs may stay locked until process exit; clean unused generations on an explicit management visit.</summary>
    public async Task CleanupUnusedAsync(CancellationToken cancellationToken = default)
    {
        using var storage = await _storage.EnterAsync(cancellationToken).ConfigureAwait(false);
        await Task.Run(() =>
        {
            var packages = Path.Combine(_root, "packages");
            if (!Directory.Exists(packages)) return;
            EnsureNoReparsePoints(packages);
            var state = ReadStateIfPresent();
            if (state is null) return; // Without the installation index no generation is known to be unused.
            var active = state.Plugins.Select(p => PackageDirectory(p.Manifest.Id, p.Generation)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var idDirectory in Directory.EnumerateDirectories(packages))
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureNoReparsePoints(idDirectory);
                foreach (var generationDirectory in Directory.EnumerateDirectories(idDirectory))
                    if (!active.Contains(generationDirectory)) TryDeleteDirectory(generationDirectory);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static T Deserialize<T>(byte[] bytes) => JsonSerializer.Deserialize<T>(bytes, PluginJson.Options)
        ?? throw new InvalidDataException("Invalid plugin JSON.");

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
