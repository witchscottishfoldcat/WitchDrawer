using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.Plugins;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Plugins;

namespace WitchDrawer.App.ViewModels;

public sealed class PluginsViewModel : ObservableObject, IDisposable
{
    private readonly PluginService _service;
    private readonly PluginRuntime _runtime;
    private readonly IAppLogger _logger;
    private readonly IDialogService _dialogs;
    private readonly Func<string, Task> _openLink;
    private PluginCatalog _catalog = new();
    private bool _isBusy;
    private bool _loaded;
    private int _reloadVersion;
    private long? _lastRefresh;
    private string _status = "";
    public ObservableCollection<PluginRowViewModel> Items { get; } = [];
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand ImportCommand { get; }
    public IRelayCommand SubmitCommand { get; }
    public IRelayCommand GuideCommand { get; }
    public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public bool IsEmpty => Items.Count == 0;

    internal PluginsViewModel(PluginService service, PluginRuntime runtime, IAppLogger logger,
        IDialogService dialogs, Func<string, Task> openLink)
    {
        _dialogs = dialogs;
        _openLink = openLink;
        _service = service; _runtime = runtime; _logger = logger;
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(), () => !IsBusy);
        ImportCommand = new AsyncRelayCommand(ImportAsync, () => !IsBusy);
        SubmitCommand = new RelayCommand(() => OpenUrl(PluginService.SubmissionUrl));
        GuideCommand = new RelayCommand(() => OpenUrl("https://github.com/witchscottishfoldcat/WitchDrawer.Plugins"));
        runtime.Changed += OnRuntimeChanged;
        Strings.LanguageChanged += OnLanguageChanged;
    }

    private void OnRuntimeChanged()
    {
        if (_loaded && !IsBusy) Infrastructure.FireAndForget.Run(ReloadAsync(), _logger, "Plugin list refresh failed.");
    }
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (Application.Current is { } app)
            app.Dispatcher.BeginInvoke(OnRuntimeChanged);
    }
    public void Dispose() { ++_reloadVersion; _runtime.Changed -= OnRuntimeChanged; Strings.LanguageChanged -= OnLanguageChanged; }

    public Task LoadAsync()
    {
        // LazyPageHost retains the page. Recheck only on a later visit, never on a timer.
        if (_lastRefresh is long last && Environment.TickCount64 - last < 60_000) return Task.CompletedTask;
        return RefreshAsync();
    }
    internal Task RefreshAsync(PluginManifest? checkFor = null) => RunAsync(async () =>
    {
        if (!_loaded)
        {
            await _runtime.EnsureInitializedAsync();
            await _service.CleanupUnusedAsync();
            _loaded = true;
        }
        if (checkFor is not null) Status = Strings.Get("CheckingForUpdates");
        var result = await _service.RefreshCatalogAsync();
        _catalog = result.Catalog;
        _lastRefresh = result.Offline ? null : Environment.TickCount64;
        Status = result.Offline ? Strings.Get("PluginOfflineCatalog")
            : checkFor is null ? Strings.Get("PluginCatalogUpdated") : UpdateStatus(checkFor);
    });

    private string UpdateStatus(PluginManifest installed)
    {
        var latest = _catalog.Plugins.Find(entry => entry.Plugin.Id == installed.Id)?.Plugin;
        if (latest is null) return Strings.Format("PluginMissingFromCatalog", installed.Name);
        if (!PluginRowViewModel.IsNewer(latest, installed))
            return Strings.Format("PluginNoNewerVersion", installed.Name, installed.Version);
        return Strings.Format(_service.IsCompatible(latest) ? "PluginNewVersionFound" : "PluginNewVersionIncompatible",
            installed.Name, latest.Version);
    }

    internal async Task RunAsync(Func<Task> operation)
    {
        if (IsBusy) return;
        IsBusy = true;
        NotifyCommands();
        Status = Strings.Get("PluginWorking");
        try
        {
            await operation();
            if (Status == Strings.Get("PluginWorking")) Status = Strings.Get("PluginOperationCompleted");
            await ReloadAsync();
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Plugin management operation failed.");
            Status = Strings.Format("PluginOperationFailed", exception.GetBaseException().Message);
            // Preserve list access after a failed download/start; state remains owned by Core.
            try { await ReloadAsync(); } catch (Exception readException) { _logger.Error(readException, "Plugin state reload failed."); }
        }
        finally { IsBusy = false; NotifyCommands(); }
    }

    private async Task ReloadAsync()
    {
        var version = ++_reloadVersion;
        var installed = (await _service.GetInstalledAsync()).ToDictionary(plugin => plugin.Manifest.Id);
        if (version != _reloadVersion) return;
        var catalog = _catalog.Plugins.ToDictionary(entry => entry.Plugin.Id);
        for (var index = Items.Count - 1; index >= 0; --index)
        {
            var id = Items[index].Manifest.Id;
            if (!catalog.ContainsKey(id) && !installed.ContainsKey(id)) Items.RemoveAt(index);
        }

        // Both lists use a stable ordinal order, so surviving entries keep their controls and keyboard focus.
        var position = 0;
        foreach (var id in catalog.Keys.Union(installed.Keys).Order(StringComparer.Ordinal))
        {
            var entry = catalog.GetValueOrDefault(id);
            var plugin = installed.GetValueOrDefault(id);
            if (position == Items.Count || Items[position].Manifest.Id != id)
                Items.Insert(position, new PluginRowViewModel(entry, plugin, this, _service, _runtime));
            else if (!Items[position].TryReuse(entry, plugin, _runtime))
                Items[position] = new PluginRowViewModel(entry, plugin, this, _service, _runtime);
            position++;
        }
        OnPropertyChanged(nameof(IsEmpty));
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        RefreshCommand.NotifyCanExecuteChanged(); ImportCommand.NotifyCanExecuteChanged();
        foreach (var row in Items)
        {
            row.InstallCommand.NotifyCanExecuteChanged(); row.ToggleEnabledCommand.NotifyCanExecuteChanged();
            row.CheckForUpdatesCommand.NotifyCanExecuteChanged();
            row.ResetSizeCommand.NotifyCanExecuteChanged();
            row.UninstallCommand.NotifyCanExecuteChanged(); row.SettingsCommand.NotifyCanExecuteChanged();
        }
    }

    internal Task InstallAsync(PluginCatalogEntry entry, InstalledPlugin? installed, bool disableFirst) => RunAsync(async () =>
    {
        if (!ConfirmTrust(entry.Plugin, disableFirst)) { Status = Strings.Get("PluginCancelled"); return; }
        var id = entry.Plugin.Id;
        var restoreOnFailure = disableFirst && _runtime.IsRunning(id);
        if (disableFirst) await _runtime.DisableAsync(id);
        try { await _service.InstallFromCatalogAsync(entry); }
        catch when (restoreOnFailure)
        {
            // Only restart the previously trusted generation, never an unconfirmed replacement.
            var previous = (await _service.GetInstalledAsync()).FirstOrDefault(p => p.Manifest.Id == id);
            if (previous is not null && previous.Generation == installed?.Generation)
                await _runtime.EnableAsync(id);
            throw;
        }
        Status = Strings.Get("PluginInstalledDisabled");
    });

    private Task ImportAsync() => RunAsync(async () =>
    {
        var package = _dialogs.SelectPluginPackage();
        if (package is null) { Status = Strings.Get("PluginCancelled"); return; }
        var preview = await _service.PreviewPackageAsync(package);
        if (!ConfirmTrust(preview.Manifest)) { Status = Strings.Get("PluginCancelled"); return; }
        await _service.InstallLocalAsync(package, preview.Sha256);
        Status = Strings.Get("PluginInstalledDisabled");
    });

    private bool ConfirmTrust(PluginManifest manifest, bool disableFirst = false) => _dialogs.Confirm(
        Strings.Format("PluginTrustMessage", $"{manifest.Name} v{manifest.Version}", manifest.Author, manifest.RepositoryUrl,
            PluginRowViewModel.FormatCapabilities(manifest)),
        Strings.Get(disableFirst ? "PluginDisableAndUpdate" : "PluginCenter"));

    internal Task UninstallAsync(string id) => RunAsync(async () =>
    {
        if (!_dialogs.Confirm(Strings.Get("PluginConfirmUninstall"), Strings.Get("PluginCenter"))) { Status = Strings.Get("PluginCancelled"); return; }
        await _runtime.DisableAsync(id);
        await _service.UninstallAsync(id);
        Status = Strings.Get("PluginUninstalled");
    });

    internal async void OpenUrl(string url)
    {
        try { await _openLink(url); }
        catch (Exception exception) { _logger.Error(exception, "Failed to open plugin link."); Status = Strings.Format("PluginOperationFailed", exception.Message); }
    }
}
