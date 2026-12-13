using CommunityToolkit.Mvvm.Input;
using WitchDrawer.App.Plugins;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Plugins;

namespace WitchDrawer.App.ViewModels;

public sealed class PluginRowViewModel
{
    public PluginManifest Manifest { get; }
    private readonly bool _running;
    private readonly string? _error;
    private readonly string _language = Strings.Culture.Name;
    public InstalledPlugin? Installed { get; private set; }
    public PluginCatalogEntry? CatalogEntry { get; }
    public string Name => Manifest.Name;
    public string Description => Manifest.Description;
    public string Details => $"{Manifest.Author} · {Manifest.Version}";
    public string Capabilities => FormatCapabilities(Manifest);
    public string? CatalogDetails => CatalogEntry is { Plugin: var plugin } ? $"{plugin.Author} · {plugin.Version}" : null;
    public string? CatalogCapabilities => CatalogEntry is null ? null : FormatCapabilities(CatalogEntry.Plugin);
    public string? CatalogState { get; }
    internal static string FormatCapabilities(PluginManifest manifest) => manifest.Permissions.Length == 0 ? Strings.Get("PluginNoCapabilities")
        : string.Join(" · ", manifest.Permissions.Select(p => Strings.Get(p switch
        {
            "network" => "PluginNetwork", "system-metrics" => "PluginMetrics", _ => "PluginFiles"
        })));
    public string State { get; }
    public bool IsInstalled => Installed is not null;
    public bool ShowInstallAction { get; }
    public bool ShowCheckForUpdates => IsInstalled && !ShowInstallAction;
    public bool HasScreenshot => CatalogEntry?.ScreenshotUrl is not null;
    public string ToggleLabel { get; }
    public string InstallLabel { get; }
    public IAsyncRelayCommand InstallCommand { get; }
    public IAsyncRelayCommand CheckForUpdatesCommand { get; }
    public IAsyncRelayCommand ToggleEnabledCommand { get; }
    public IAsyncRelayCommand ResetSizeCommand { get; }
    public IAsyncRelayCommand UninstallCommand { get; }
    public IRelayCommand SettingsCommand { get; }
    public IRelayCommand SourceCommand { get; }
    public IRelayCommand CatalogSourceCommand { get; }
    public IRelayCommand ManageCommand { get; }
    public IRelayCommand ScreenshotCommand { get; }

    internal PluginRowViewModel(PluginCatalogEntry? catalog, InstalledPlugin? installed, PluginsViewModel owner,
        PluginService service, PluginRuntime runtime)
    {
        CatalogEntry = catalog;
        Installed = installed;
        Manifest = installed?.Manifest ?? catalog!.Plugin;
        var compatible = catalog is not null && service.IsCompatible(catalog.Plugin);
        var update = compatible && installed is not null && IsNewer(catalog!.Plugin, installed.Manifest);
        var running = _running = runtime.IsRunning(Manifest.Id);
        var enabled = running || installed?.Enabled == true;
        var disableFirst = update && enabled;
        CatalogState = catalog is null ? null : !compatible ? Strings.Get("PluginIncompatible")
            : update ? Strings.Format("PluginUpdateAvailable", catalog.Plugin.Version)
            : installed is not null ? Strings.Get("PluginInstalled") : null;
        ShowInstallAction = catalog is not null && (installed is null || update);
        ToggleLabel = Strings.Get(enabled ? "PluginDisable" : "PluginEnable");
        InstallLabel = Strings.Get(installed is null ? "PluginInstall" : disableFirst ? "PluginDisableAndUpdate" : "PluginUpdate");
        _error = runtime.GetError(Manifest.Id);
        State = _error ?? (!service.IsCompatible(Manifest) ? Strings.Get("PluginIncompatible")
            : update ? Strings.Format(running ? "PluginRunningUpdateAvailable" : "PluginUpdateAvailable", catalog!.Plugin.Version)
            : running ? Strings.Get("PluginRunning") : installed is null ? Strings.Get("PluginNotInstalled")
            : Strings.Get("PluginDisabled"));
        InstallCommand = new AsyncRelayCommand(() => owner.InstallAsync(catalog!, installed, disableFirst),
            () => !owner.IsBusy && compatible && ShowInstallAction);
        CheckForUpdatesCommand = new AsyncRelayCommand(() => owner.RefreshAsync(Manifest),
            () => !owner.IsBusy && !owner.IsRefreshing && ShowCheckForUpdates);
        ToggleEnabledCommand = new AsyncRelayCommand(
            () => owner.RunAsync(() => enabled ? runtime.DisableAsync(Manifest.Id) : runtime.EnableAsync(Manifest.Id)),
            () => !owner.IsBusy && IsInstalled && (enabled || service.IsCompatible(Manifest)));
        ResetSizeCommand = new AsyncRelayCommand(() => owner.RunAsync(() => runtime.ResetSizeAsync(Manifest.Id)),
            () => !owner.IsBusy && installed is not null);
        UninstallCommand = new AsyncRelayCommand(() => owner.UninstallAsync(Manifest.Id), () => !owner.IsBusy && installed is not null);
        SettingsCommand = new RelayCommand(() => runtime.ShowSettings(Manifest.Id), () => !owner.IsBusy && running);
        SourceCommand = new RelayCommand(() => owner.OpenUrl(Manifest.RepositoryUrl));
        CatalogSourceCommand = new RelayCommand(() => owner.OpenUrl(catalog!.Plugin.RepositoryUrl), () => catalog is not null);
        ManageCommand = new RelayCommand(() => owner.Manage(this), () => IsInstalled);
        ScreenshotCommand = new RelayCommand(() => owner.OpenUrl(catalog!.ScreenshotUrl!), () => HasScreenshot);
    }

    internal bool TryReuse(PluginCatalogEntry? catalog, InstalledPlugin? installed, PluginRuntime runtime)
    {
        if (_language != Strings.Culture.Name || _running != runtime.IsRunning(Manifest.Id)
            || _error != runtime.GetError(Manifest.Id) || Installed?.Generation != installed?.Generation
            || Installed?.Enabled != installed?.Enabled || (CatalogEntry is null) != (catalog is null))
            return false;

        // A generation fixes the installed manifest. Catalog refresh deserializes a new permissions array.
        if (catalog is not null && CatalogEntry is { } old)
        {
            if (old != (catalog with { Plugin = old.Plugin })
                || old.Plugin != (catalog.Plugin with { Permissions = old.Plugin.Permissions })
                || !old.Plugin.Permissions.SequenceEqual(catalog.Plugin.Permissions))
                return false;
        }
        Installed = installed;
        return true;
    }

    internal static bool IsNewer(PluginManifest candidate, PluginManifest installed) =>
        PluginValidation.ParseVersion(candidate.Version) > PluginValidation.ParseVersion(installed.Version);
}
