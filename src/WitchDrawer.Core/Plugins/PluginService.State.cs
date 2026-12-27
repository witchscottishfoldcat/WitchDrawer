using System.Text.Json;

namespace WitchDrawer.Core.Plugins;

public sealed partial class PluginService
{
    public Task SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken = default) =>
        MutateAsync(id, plugin => plugin with { Enabled = enabled }, cancellationToken);

    public Task SavePositionAsync(string id, double left, double top, CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(left) || !double.IsFinite(top)) throw new ArgumentException("Invalid widget position.");
        return MutateAsync(id, p => p with { Left = left, Top = top, LeftPixels = null, TopPixels = null }, cancellationToken);
    }

    public Task SaveLayoutAsync(string id, double left, double top, double width, double height, CancellationToken cancellationToken = default) =>
        SavePreferredLayoutAsync(id, left, top, width, height, null, null, cancellationToken);

    public Task ResetSizeAsync(string id, CancellationToken cancellationToken = default) =>
        MutateAsync(id, p => p with { Width = null, Height = null }, cancellationToken);

    public Task SavePreferredLayoutAsync(string id, double left, double top, double? width, double? height,
        int? leftPixels, int? topPixels, CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(left) || !double.IsFinite(top) || width.HasValue != height.HasValue
            || (width is double w && height is double h && !IsValidSize(w, h))
            || (leftPixels is null) != (topPixels is null))
            throw new ArgumentException("Invalid widget layout.");

        return MutateAsync(id, p => p with
        {
            Left = left, Top = top, Width = width, Height = height,
            LeftPixels = leftPixels, TopPixels = topPixels
        }, cancellationToken);
    }

    private static bool IsValidSize(double width, double height) =>
        double.IsFinite(width) && double.IsFinite(height) && width is >= 80 and <= 8192 && height is >= 64 and <= 8192;

    public Task SaveSettingsAsync(string id, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken = default,
        string? expectedGeneration = null)
    {
        if (settings.Count > 100 || settings.Any(kv => kv.Key.Length > 100 || kv.Value is null || kv.Value.Length > 4000))
            throw new ArgumentException("Oversized plugin settings.");
        var copy = settings.ToDictionary(kv => kv.Key, kv => kv.Value);
        return MutateAsync(id, p => p with { Settings = copy }, cancellationToken, reserveLifecycleSpace: true, expectedGeneration: expectedGeneration);
    }

    private async Task MutateAsync(string id, Func<InstalledPlugin, InstalledPlugin> mutate,
        CancellationToken cancellationToken, bool reserveLifecycleSpace = false, string? expectedGeneration = null)
    {
        PluginValidation.ValidateId(id);
        using var storage = await _storage.EnterAsync(cancellationToken).ConfigureAwait(false);
        await Task.Run(() =>
        {
            var state = ReadState();
            var index = state.Plugins.FindIndex(p => p.Manifest.Id == id);
            if (index < 0) throw new InvalidOperationException("Plugin is not installed.");
            cancellationToken.ThrowIfCancellationRequested();
            if (expectedGeneration is not null && state.Plugins[index].Generation != expectedGeneration)
                throw new InvalidOperationException("Plugin installation has changed.");
            state.Plugins[index] = mutate(state.Plugins[index]);
            cancellationToken.ThrowIfCancellationRequested();
            WriteState(state, reserveLifecycleSpace);
        }, cancellationToken).ConfigureAwait(false);
    }

    private PluginState ReadState() => ReadStateIfPresent() ?? new();

    private PluginState? ReadStateIfPresent()
    {
        if (!File.Exists(StatePath)) return null;
        EnsureNoReparsePoints(StatePath);
        if (new FileInfo(StatePath).Length > MaxStateBytes) throw new InvalidDataException("Oversized plugin state.");
        var state = Deserialize<PluginState>(File.ReadAllBytes(StatePath));
        if (state.SchemaVersion != 1 || state.Plugins is null || state.Plugins.Count > MaxInstalledPlugins) throw new InvalidDataException("Invalid plugin state.");
        var ids = new HashSet<string>();
        for (var index = 0; index < state.Plugins.Count; index++)
        {
            var plugin = state.Plugins[index];
            PluginValidation.Validate(plugin.Manifest);
            PackageDirectory(plugin.Manifest.Id, plugin.Generation);
            PluginValidation.ValidateHash(plugin.Sha256);
            if (!ids.Add(plugin.Manifest.Id) || plugin.Settings is null || plugin.Files is null
                || plugin.Left is { } left && !double.IsFinite(left) || plugin.Top is { } top && !double.IsFinite(top)
                || (plugin.LeftPixels is null) != (plugin.TopPixels is null)
                || (plugin.Width is null) != (plugin.Height is null)
                || plugin.Width is { } width && plugin.Height is { } height && !IsValidSize(width, height))
                throw new InvalidDataException("Invalid plugin state.");
            try { state.Plugins[index] = plugin with { Files = new(plugin.Files, StringComparer.OrdinalIgnoreCase) }; }
            catch (ArgumentException exception) { throw new InvalidDataException("Duplicate installed package paths.", exception); }
        }
        return state;
    }

    private void WriteState(PluginState state, bool reserveLifecycleSpace = false)
    {
        if (state.Plugins.Count > MaxInstalledPlugins)
            throw new InvalidDataException("Too many installed plugins.");

        var byteLimit = MaxStateBytes - (reserveLifecycleSpace ? state.Plugins.Count * LifecycleBytesPerPlugin : 0);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, PluginJson.Options);
        if (bytes.Length > byteLimit)
        {
            // Recover space from older readable indexes at the limit without dropping settings.
            bytes = JsonSerializer.SerializeToUtf8Bytes(state, CompactStateJson);
            if (bytes.Length > byteLimit)
                throw new InvalidDataException("Oversized plugin state.");
        }

        WriteAtomic(StatePath, bytes);
    }

    private void WriteAtomic(string path, byte[] bytes)
    {
        EnsureSafeDirectory(Path.GetDirectoryName(path)!);
        EnsureNoReparsePoints(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(true); }
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
