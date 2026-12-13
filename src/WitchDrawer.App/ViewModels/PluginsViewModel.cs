using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Data;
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
    private bool _isRefreshing;
    private bool _loaded;
    private bool _disposed;
    private bool _showingInstalled;
    private PluginRowViewModel? _selectedInstalled;
    private int _reloadVersion;
    private int _operationVersion;
    private long? _lastRefresh;
    private string _status = "";
    public ObservableCollection<PluginRowViewModel> Items { get; } = [];
    public ListCollectionView CatalogItems { get; }
    public ListCollectionView InstalledItems { get; }
    public bool ShowingInstalled { get => _showingInstalled; set => SetProperty(ref _showingInstalled, value); }
    public PluginRowViewModel? SelectedInstalled { get => _selectedInstalled; set => SetProperty(ref _selectedInstalled, value); }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand ImportCommand { get; }
    public IRelayCommand SubmitCommand { get; }
    public IRelayCommand GuideCommand { get; }
    public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public bool IsRefreshing { get => _isRefreshing; private set => SetProperty(ref _isRefreshing, value); }

    internal PluginsViewModel(PluginService service, PluginRuntime runtime, IAppLogger logger,
        IDialogService dialogs, Func<string, Task> openLink)
    {
        _dialogs = dialogs;
        _openLink = openLink;
        _service = service; _runtime = runtime; _logger = logger;
        // Both tabs share the same live rows. An installed catalog entry belongs
        // to both views, while a local-only package belongs solely to My plugins.
        CatalogItems = new ListCollectionView(Items) { Filter = item => item is PluginRowViewModel { CatalogEntry: not null } };
        InstalledItems = new ListCollectionView(Items) { Filter = item => item is PluginRowViewModel { IsInstalled: true } };
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(), () => !IsBusy && !IsRefreshing);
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
            app.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                Status = IsBusy ? Strings.Get("PluginWorking") : IsRefreshing ? Strings.Get("PluginRefreshing") : "";
                OnRuntimeChanged();
            });
    }
    public void Dispose() { _disposed = true; ++_reloadVersion; _runtime.Changed -= OnRuntimeChanged; Strings.LanguageChanged -= OnLanguageChanged; }

    public Task LoadAsync()
    {
        // LazyPageHost retains the page. Recheck only on a later visit, never on a timer.
        if (_lastRefresh is long last && Environment.TickCount64 - last < 60_000) return Task.CompletedTask;
        return RefreshAsync();
    }
    internal async Task RefreshAsync(PluginManifest? checkFor = null)
    {
        if (IsBusy || IsRefreshing || _disposed) return;
        if (!_loaded)
        {
            await RunAsync(async () =>
            {
                await _runtime.EnsureInitializedAsync();
                await _service.CleanupUnusedAsync();
                _catalog = await _service.GetCachedCatalogAsync();
                _loaded = true;
            });
            if (!_loaded || _disposed) return;
        }

        // A slow catalog request must not block local management or overwrite
        // the result of a more recent install, toggle or uninstall.
        var operation = _operationVersion;
        IsRefreshing = true;
        NotifyCommands();
        Status = Strings.Get(checkFor is null ? "PluginRefreshing" : "CheckingForUpdates");
        try
        {
            var result = await _service.RefreshCatalogAsync();
            if (_disposed) return;
            _catalog = result.Catalog;
            _lastRefresh = result.Offline ? null : Environment.TickCount64;
            if (!IsBusy) await ReloadAsync();
            if (operation == _operationVersion)
                Status = result.Offline ? Strings.Get("PluginOfflineCatalog")
                    : checkFor is null ? Strings.Get("PluginCatalogUpdated") : UpdateStatus(checkFor);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Plugin catalog refresh failed.");
            if (operation == _operationVersion) Status = Strings.Format("PluginOperationFailed", exception.GetBaseException().Message);
        }
        finally { IsRefreshing = false; NotifyCommands(); }
    }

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
        if (IsBusy || _disposed) return;
        ++_operationVersion;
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
        if (_disposed || version != _reloadVersion) return;
        var selectedId = SelectedInstalled?.Manifest.Id;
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
        if (selectedId is not null)
            SelectedInstalled = Items.FirstOrDefault(row => row.IsInstalled && row.Manifest.Id == selectedId);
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

    internal void Manage(PluginRowViewModel row)
    {
        ShowingInstalled = true;
        SelectedInstalled = row;
    }

    private async Task RunInstallAsync(Func<Task<InstalledPlugin?>> install)
    {
        InstalledPlugin? result = null;
        await RunAsync(async () =>
        {
            result = await install();
            Status = Strings.Get(result is null ? "PluginCancelled" : "PluginInstalledDisabled");
        });
        if (result is not null && Items.FirstOrDefault(row => row.Manifest.Id == result.Manifest.Id
            && row.Installed?.Generation == result.Generation) is { } installedRow)
            Manage(installedRow);
    }

    internal Task InstallAsync(PluginCatalogEntry entry, InstalledPlugin? installed, bool disableFirst) => RunInstallAsync(async () =>
    {
        if (!ConfirmTrust(entry.Plugin, disableFirst)) return null;
        var id = entry.Plugin.Id;
        var restoreOnFailure = disableFirst && _runtime.IsRunning(id);
        if (disableFirst) await _runtime.DisableAsync(id);
        try { return await _service.InstallFromCatalogAsync(entry); }
        catch when (restoreOnFailure)
        {
            // Only restart the previously trusted generation, never an unconfirmed replacement.
            var previous = (await _service.GetInstalledAsync()).FirstOrDefault(p => p.Manifest.Id == id);
            if (previous is not null && previous.Generation == installed?.Generation)
                await _runtime.EnableAsync(id);
            throw;
        }
    });

    private Task ImportAsync() => RunInstallAsync(async () =>
    {
        var package = _dialogs.SelectPluginPackage();
        if (package is null) return null;
        var preview = await _service.PreviewPackageAsync(package);
        if (!ConfirmTrust(preview.Manifest)) return null;
        return await _service.InstallLocalAsync(package, preview.Sha256);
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
