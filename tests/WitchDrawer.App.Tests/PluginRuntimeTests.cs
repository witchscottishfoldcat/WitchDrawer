using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.Loader;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.Plugins;
using WitchDrawer.App.ViewModels;
using WitchDrawer.App.Views;
using WitchDrawer.Core;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Plugins;
using WitchDrawer.Native.Windows;
using WitchDrawer.PluginSdk;

namespace WitchDrawer.App.Tests;

// The widget runtime shows real desktop windows and reacts to other windows' layout changes.
[Collection("Desktop window ordering")]
public sealed class PluginRuntimeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WitchDrawerPluginRuntimeTests", Guid.NewGuid().ToString("N"));
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
    private static string ClockOutput => Path.Combine(RepoRoot, "plugins", "samples", "Clock", "bin",
        new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name, "net10.0-windows");
    private PluginService Service() => new(new AppPaths(_root), new Version(1, 4, 4), "");

    private Task<InstalledPlugin> InstallClockAsync(PluginService service, bool invalid = false) => InstallAsync(service, ClockOutput, "WitchDrawer.Clock", invalid);

    private async Task<InstalledPlugin> InstallAsync(PluginService service, string output, string assembly, bool invalid = false)
    {
        var path = CreatePackage(output, assembly, invalid);
        return await service.InstallLocalAsync(path, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    }

    private string CreatePackage(string output, string assembly, bool invalid = false)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(Path.Combine(output, "plugin.json"), "plugin.json");
            if (invalid) { using var stream = zip.CreateEntry(assembly + ".dll").Open(); stream.Write([0, 1, 2]); }
            else
            {
                zip.CreateEntryFromFile(Path.Combine(output, assembly + ".dll"), assembly + ".dll");
                zip.CreateEntryFromFile(Path.Combine(output, assembly + ".deps.json"), assembly + ".deps.json");
            }
        }
        return path;
    }

    [Fact]
    public Task DisabledPluginDoesNotLoadEvenWhenDllIsInvalid() => OnStaAsync(async () =>
    {
        using var service = Service();
        await InstallClockAsync(service, invalid: true);
        var runtime = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        await runtime.EnsureInitializedAsync();
        Assert.False(runtime.IsRunning("witchdrawer.clock"));
        Assert.Null(runtime.GetError("witchdrawer.clock"));
        Assert.False(Assert.Single(await service.GetInstalledAsync()).Enabled);
        await runtime.ShutdownAsync();
    });

    [Fact]
    public Task InvalidEnabledPluginIsDisabledWithoutBreakingStartup() => OnStaAsync(async () =>
    {
        using var service = Service();
        await InstallClockAsync(service, invalid: true);
        await service.SetEnabledAsync("witchdrawer.clock", true);
        var runtime = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        await runtime.EnsureInitializedAsync();
        Assert.False(runtime.IsRunning("witchdrawer.clock"));
        Assert.NotNull(runtime.GetError("witchdrawer.clock"));
        Assert.False(Assert.Single(await service.GetInstalledAsync()).Enabled);
        await runtime.ShutdownAsync();
    });

    [Fact]
    public Task ClockUsesHostSdkAndDisposeStopsItsTimer() => OnStaAsync(async () =>
    {
        using var service = Service();
        var installed = await InstallClockAsync(service);
        var path = await service.VerifyInstalledAsync(installed);
        var context = new PluginLoadContext(path, installed);
        try
        {
            var assembly = context.LoadEntry(path);
            var type = assembly.GetType(installed.Manifest.EntryType)!;
            var widget = Assert.IsAssignableFrom<IWidgetPlugin>(Activator.CreateInstance(type));
            Assert.Same(typeof(IWidgetPlugin).Assembly, type.GetInterfaces().Single(t => t == typeof(IWidgetPlugin)).Assembly);
            IReadOnlyDictionary<string, string>? saved = null;
            var view = Assert.IsType<StackPanel>(widget.CreateView(new WidgetContext(new Dictionary<string, string>(),
                values => { saved = values; return Task.CompletedTask; }, _ => { })));
            Assert.NotEmpty(Descendants(view).OfType<TextBlock>().Single(text => text.Name == "ClockTime").Text);
            var settings = Assert.IsType<StackPanel>(widget.CreateSettingsView());
            var dialog = new PluginSettingsWindow("Clock", settings) { ShowActivated = false, Opacity = 0 };
            try
            {
                dialog.Show();
                var options = settings.Children.Cast<CheckBox>().ToArray();
                Assert.Equal(3, options.Length);
                Assert.All(options, option => Assert.IsType<Border>(option.Template.FindName("Track", option)));
                options[1].IsChecked = false;
                options[1].RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.Equal("false", saved?["showSeconds"]);
                Assert.Equal(Visibility.Collapsed, Descendants(view).OfType<TextBlock>().Single(text => text.Name == "ClockSeconds").Visibility);
            }
            finally { dialog.Close(); }
            Assert.Null(settings.Parent);
            var timer = (DispatcherTimer)type.GetField("_timer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(widget)!;
            Assert.True(timer.IsEnabled);
            widget.Dispose();
            Assert.False(timer.IsEnabled);
        }
        finally { context.Unload(); }
    });

    [Theory]
    [InlineData("zh-CN", true, true, true)]
    [InlineData("zh-CN", false, false, false)]
    [InlineData("en-US", false, true, true)]
    public Task ClockAndMonitorAlignRingsWithoutOverlappingTime(string language, bool use24Hours, bool seconds, bool date) => OnStaAsync(async () =>
    {
        using var service = Service();
        var clock = await InstallClockAsync(service);
        var output = ClockOutput.Replace(Path.Combine("Clock", "bin"), Path.Combine("Performance", "bin"), StringComparison.Ordinal);
        var monitor = await InstallAsync(service, output, "WitchDrawer.Performance");
        var contexts = new List<PluginLoadContext>();
        var culture = System.Globalization.CultureInfo.GetCultureInfo(language);
        var settings = new Dictionary<string, string>
        {
            ["use24Hours"] = use24Hours ? "true" : "false",
            ["showSeconds"] = seconds ? "true" : "false",
            ["showDate"] = date ? "true" : "false"
        };

        async Task<IWidgetPlugin> LoadAsync(InstalledPlugin installed)
        {
            var path = await service.VerifyInstalledAsync(installed);
            var context = new PluginLoadContext(path, installed);
            contexts.Add(context);
            var type = context.LoadEntry(path).GetType(installed.Manifest.EntryType)!;
            return Assert.IsAssignableFrom<IWidgetPlugin>(Activator.CreateInstance(type));
        }

        FrameworkElement Layout(IWidgetPlugin plugin)
        {
            var view = plugin.CreateView(new WidgetContext(settings, _ => Task.CompletedTask, _ => { }, () => culture));
            view.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            view.Arrange(new Rect(view.DesiredSize));
            return view;
        }

        static Rect Bounds(FrameworkElement element, FrameworkElement root) =>
            element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));

        try
        {
            using var clockPlugin = await LoadAsync(clock);
            using var monitorPlugin = await LoadAsync(monitor);
            var face = Layout(clockPlugin);
            var metrics = Layout(monitorPlugin);
            var day = Assert.Single(Descendants(face).OfType<System.Windows.Shapes.Ellipse>());
            var rings = Descendants(metrics).OfType<System.Windows.Shapes.Ellipse>().ToArray();
            Assert.Equal(2, rings.Length);
            Assert.Equal(face.DesiredSize.Width, metrics.DesiredSize.Width);
            Assert.All(rings, ring => Assert.Equal(day.RenderSize, ring.RenderSize));
            var dayBounds = Bounds(day, face);
            Assert.Equal(dayBounds.Left, rings.Max(ring => Bounds(ring, metrics).Left), 3);
            var texts = Descendants(face).OfType<TextBlock>().ToArray();
            var suffix = texts.Single(text => text.Name == "ClockSeconds");
            Assert.Equal(seconds ? Visibility.Visible : Visibility.Collapsed, suffix.Visibility);
            Assert.EndsWith("%", texts.Single(text => text.Name == "DayProgress").Text);
            foreach (var text in texts.Where(t => t.ActualWidth > 0 && Bounds(t, face).Left < dayBounds.Left))
                Assert.True(Bounds(text, face).Right <= dayBounds.Left, text.Text);
        }
        finally { foreach (var context in contexts) context.Unload(); }
    });

    [Fact]
    public Task RunningClockShowsCatalogUpgradeAndOnlyStopsAfterConfirmation() => OnStaAsync(async () =>
    {
        var server = new CatalogHandler();
        using var client = new HttpClient(server);
        using var service = new PluginService(new AppPaths(_root), new Version(1, 4, 4), "", http: client);
        var installed = await InstallClockAsync(service);
        var id = installed.Manifest.Id;
        var next = installed.Manifest with { Version = "9.0.0" };
        using (var package = new MemoryStream())
        {
            using (var zip = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
            {
                zip.CreateEntryFromFile(Path.Combine(ClockOutput, next.EntryAssembly), next.EntryAssembly);
                using var manifest = zip.CreateEntry("plugin.json").Open();
                JsonSerializer.Serialize(manifest, next, PluginJson.Options);
            }
            server.Package = package.ToArray();
        }
        var entry = new PluginCatalogEntry
        {
            Plugin = next, Sha256 = Convert.ToHexString(SHA256.HashData(server.Package)),
            PackageUrl = next.RepositoryUrl + "/releases/download/v9.0.0/clock.zip"
        };
        server.Entry = entry with { Plugin = installed.Manifest };
        await service.SaveSettingsAsync(id, new Dictionary<string, string> { ["showSeconds"] = "false" });
        await service.SetEnabledAsync(id, true);
        var runtime = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        var dialogs = new PluginDialogs();
        using var page = new PluginsViewModel(service, runtime, NullAppLogger.Instance, dialogs, _ => Task.CompletedTask);
        try
        {
            await page.LoadAsync();
            await page.LoadAsync();
            Assert.Equal(1, server.Refreshes);
            var current = Assert.Single(page.Items);
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var sessions = (System.Collections.IDictionary)typeof(PluginRuntime).GetField("_sessions", flags)!.GetValue(runtime)!;
            var session = sessions[id]!;
            var plugin = session.GetType().GetProperty("Plugin")!.GetValue(session)!;
            var oldContext = (WidgetContext)plugin.GetType().GetField("_context", flags)!.GetValue(plugin)!;
            Assert.True(current.ShowCheckForUpdates);
            Assert.True(current.CheckForUpdatesCommand.CanExecute(null));
            server.Entry = entry;
            await current.CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.Equal(2, server.Refreshes);
            Assert.Equal(Strings.Format("PluginNewVersionFound", installed.Manifest.Name, next.Version), page.Status);
            Assert.True(runtime.IsRunning(id));
            Assert.Equal(0, server.Downloads);
            var row = Assert.Single(page.Items);
            Assert.False(row.ShowCheckForUpdates);
            Assert.Contains(installed.Manifest.Version, row.Details);
            Assert.Contains(next.Version, row.CatalogDetails);
            Assert.Equal(Strings.Format("PluginUpdateAvailable", next.Version), row.CatalogState);
            Assert.Equal(Strings.Format("PluginRunningUpdateAvailable", next.Version), row.State);
            Assert.Equal(Strings.Get("PluginDisableAndUpdate"), row.InstallLabel);
            Assert.True(row.ShowInstallAction);
            Assert.True(row.InstallCommand.CanExecute(null));

            await row.InstallCommand.ExecuteAsync(null);
            Assert.Contains(next.Version, dialogs.Message);
            Assert.True(runtime.IsRunning(id));
            Assert.Equal(0, server.Downloads);

            dialogs.Accept = true;
            server.Entry = entry with { Sha256 = new string('0', 64) };
            await page.RefreshCommand.ExecuteAsync(null);
            await Assert.Single(page.Items).InstallCommand.ExecuteAsync(null);
            Assert.Equal(1, server.Downloads);
            Assert.True(runtime.IsRunning(id));
            Assert.Equal(installed.Generation, Assert.Single(await service.GetInstalledAsync()).Generation);

            server.Entry = entry with { Plugin = next with { MinHostVersion = "99.0.0" } };
            await page.RefreshCommand.ExecuteAsync(null);
            Assert.False(Assert.Single(page.Items).InstallCommand.CanExecute(null));
            await Assert.Single(page.Items).CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.Equal(Strings.Format("PluginNewVersionIncompatible", installed.Manifest.Name, next.Version), page.Status);
            server.Entry = entry;
            await page.RefreshCommand.ExecuteAsync(null);
            await Assert.Single(page.Items).InstallCommand.ExecuteAsync(null);
            var updated = Assert.Single(page.Items);
            Assert.Equal(next.Version, updated.Manifest.Version);
            Assert.False(runtime.IsRunning(id));
            Assert.False(updated.Installed!.Enabled);
            Assert.Equal("false", updated.Installed.Settings["showSeconds"]);
            Assert.False(updated.InstallCommand.CanExecute(null));
            Assert.False(updated.ShowInstallAction);
            Assert.True(updated.ShowCheckForUpdates);
            await page.RefreshCommand.ExecuteAsync(null);
            Assert.Same(updated, Assert.Single(page.Items));
            Assert.True(updated.ToggleEnabledCommand.CanExecute(null));

            var stale = new Dictionary<string, string> { ["showSeconds"] = "true" };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => oldContext.SaveSettingsAsync(stale));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.SaveSettingsAsync(id, stale, expectedGeneration: installed.Generation));
            Assert.Equal("false", Assert.Single(await service.GetInstalledAsync()).Settings["showSeconds"]);
        }
        finally { await runtime.ShutdownAsync(); }
    });

    private sealed class PluginDialogs : IDialogService
    {
        public bool Accept { get; set; }
        public string? Package { get; init; }
        public string Message { get; private set; } = "";
        public bool Confirm(string message, string title) { Message = message; return Accept; }
        public string? SelectPluginPackage() => Package;
    }

    [Fact]
    public Task MarketplaceInstallSelectsMyPluginAndUninstallKeepsListing() => OnStaAsync(async () =>
    {
        var package = CreatePackage(ClockOutput, "WitchDrawer.Clock");
        var server = new CatalogHandler { Package = await File.ReadAllBytesAsync(package) };
        using var client = new HttpClient(server);
        using var service = new PluginService(new AppPaths(_root), new Version(1, 4, 4), "", http: client);
        var preview = await service.PreviewPackageAsync(package);
        server.Entry = new PluginCatalogEntry
        {
            Plugin = preview.Manifest, Sha256 = preview.Sha256,
            PackageUrl = preview.Manifest.RepositoryUrl + "/releases/download/v1.2.0/clock.zip"
        };
        var runtime = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        var dialogs = new PluginDialogs();
        using var page = new PluginsViewModel(service, runtime, NullAppLogger.Instance, dialogs, _ => Task.CompletedTask);
        try
        {
            await page.LoadAsync();
            var listing = Assert.Single(page.CatalogItems.Cast<PluginRowViewModel>());
            Assert.True(page.InstalledItems.IsEmpty);
            Assert.False(listing.ManageCommand.CanExecute(null));
            await listing.InstallCommand.ExecuteAsync(null);
            Assert.False(page.ShowingInstalled);
            Assert.Equal(0, server.Downloads);

            dialogs.Accept = true;
            await listing.InstallCommand.ExecuteAsync(null);
            var installed = Assert.Single(page.InstalledItems.Cast<PluginRowViewModel>());
            Assert.True(page.ShowingInstalled);
            Assert.Same(installed, page.SelectedInstalled);
            Assert.Same(installed, Assert.Single(page.CatalogItems.Cast<PluginRowViewModel>()));
            Assert.False(installed.Installed!.Enabled);
            Assert.Equal(Strings.Get("PluginInstalled"), installed.CatalogState);

            page.ShowingInstalled = false;
            page.SelectedInstalled = null;
            Assert.True(installed.ManageCommand.CanExecute(null));
            installed.ManageCommand.Execute(null);
            Assert.True(page.ShowingInstalled);
            Assert.Same(installed, page.SelectedInstalled);
            await installed.UninstallCommand.ExecuteAsync(null);
            Assert.True(page.InstalledItems.IsEmpty);
            Assert.Null(page.SelectedInstalled);
            Assert.True(Assert.Single(page.CatalogItems.Cast<PluginRowViewModel>()).InstallCommand.CanExecute(null));
            Assert.Equal(1, server.Refreshes);
            Assert.Equal(1, server.Downloads);
        }
        finally { await runtime.ShutdownAsync(); }
    });

    [Fact]
    public Task LocalImportWorksDuringCatalogRefreshAndStaysInMyPluginsOnly() => OnStaAsync(async () =>
    {
        var releaseCatalog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new CatalogHandler { CatalogDelay = releaseCatalog.Task };
        using var client = new HttpClient(server);
        using var service = new PluginService(new AppPaths(_root), new Version(1, 4, 4), "", http: client);
        var runtime = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        var dialogs = new PluginDialogs { Accept = true, Package = CreatePackage(ClockOutput, "WitchDrawer.Clock") };
        using var page = new PluginsViewModel(service, runtime, NullAppLogger.Instance, dialogs, _ => Task.CompletedTask);
        var loading = page.LoadAsync();
        try
        {
            await server.CatalogRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(page.RefreshCommand.CanExecute(null));
            Assert.True(page.ImportCommand.CanExecute(null));
            await page.ImportCommand.ExecuteAsync(null);
            var installed = Assert.Single(page.InstalledItems.Cast<PluginRowViewModel>());
            Assert.True(page.ShowingInstalled);
            Assert.Same(installed, page.SelectedInstalled);
            Assert.True(installed.ToggleEnabledCommand.CanExecute(null));
            Assert.False(installed.CheckForUpdatesCommand.CanExecute(null));

            releaseCatalog.SetResult();
            await loading;
            Assert.True(page.CatalogItems.IsEmpty);
            Assert.Same(installed, Assert.Single(page.InstalledItems.Cast<PluginRowViewModel>()));
            Assert.True(installed.CheckForUpdatesCommand.CanExecute(null));
            Assert.Equal(Strings.Get("PluginInstalledDisabled"), page.Status);
            Assert.Equal(1, server.Refreshes);
        }
        finally
        {
            releaseCatalog.TrySetResult();
            await loading;
            await runtime.ShutdownAsync();
        }
    });

    [Fact]
    public Task PluginActionRowSwitchesBetweenInstallEnableAndDisable() => OnStaAsync(async () =>
    {
        var server = new CatalogHandler();
        using var client = new HttpClient(server);
        using var service = new PluginService(new AppPaths(_root), new Version(1, 4, 4), "", http: client);
        var installed = await InstallClockAsync(service);
        var id = installed.Manifest.Id;
        server.Entry = new PluginCatalogEntry
        {
            Plugin = installed.Manifest, Sha256 = installed.Sha256,
            PackageUrl = installed.Manifest.RepositoryUrl + "/releases/download/v1.2.0/clock.zip"
        };
        var runtime = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        using var page = new PluginsViewModel(service, runtime, NullAppLogger.Instance, new PluginDialogs(), _ => Task.CompletedTask);
        try
        {
            await page.LoadAsync();
            var disabled = Assert.Single(page.Items);
            Assert.Equal(Strings.Get("PluginEnable"), disabled.ToggleLabel);
            Assert.False(disabled.ShowInstallAction);
            Assert.True(disabled.ToggleEnabledCommand.CanExecute(null));
            await disabled.ToggleEnabledCommand.ExecuteAsync(null);

            var running = Assert.Single(page.Items);
            Assert.True(runtime.IsRunning(id));
            Assert.Equal(Strings.Get("PluginDisable"), running.ToggleLabel);
            Assert.False(running.ShowInstallAction);
            Assert.True(running.ToggleEnabledCommand.CanExecute(null));
            await running.ToggleEnabledCommand.ExecuteAsync(null);
            Assert.False(runtime.IsRunning(id));
            Assert.Equal(Strings.Get("PluginEnable"), Assert.Single(page.Items).ToggleLabel);

            await service.UninstallAsync(id);
            await page.RefreshCommand.ExecuteAsync(null);
            var available = Assert.Single(page.Items);
            Assert.False(available.IsInstalled);
            Assert.False(available.ShowCheckForUpdates);
            Assert.False(available.CheckForUpdatesCommand.CanExecute(null));
            Assert.False(available.HasScreenshot);
            Assert.False(available.ToggleEnabledCommand.CanExecute(null));
            Assert.True(available.ShowInstallAction);
            Assert.True(available.InstallCommand.CanExecute(null));
            Assert.Equal(Strings.Get("PluginInstall"), available.InstallLabel);
        }
        finally { await runtime.ShutdownAsync(); }
    });

    [Fact]
    public Task PluginUpdateCheckDistinguishesCurrentOfflineAndMissing() => OnStaAsync(async () =>
    {
        var server = new CatalogHandler();
        using var client = new HttpClient(server);
        using var service = new PluginService(new AppPaths(_root), new Version(1, 4, 4), "", http: client);
        var installed = await InstallClockAsync(service);
        var manifest = installed.Manifest;
        server.Entry = new PluginCatalogEntry
        {
            Plugin = manifest, Sha256 = installed.Sha256,
            PackageUrl = manifest.RepositoryUrl + "/releases/download/v1.2.0/clock.zip"
        };
        var runtime = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        using var page = new PluginsViewModel(service, runtime, NullAppLogger.Instance, new PluginDialogs(), _ => Task.CompletedTask);
        try
        {
            await page.LoadAsync();
            await Assert.Single(page.Items).CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.Equal(Strings.Format("PluginNoNewerVersion", manifest.Name, manifest.Version), page.Status);
            server.Offline = true;
            await Assert.Single(page.Items).CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.Equal(Strings.Get("PluginOfflineCatalog"), page.Status);
            Assert.Same(Assert.Single(page.InstalledItems.Cast<PluginRowViewModel>()),
                Assert.Single(page.CatalogItems.Cast<PluginRowViewModel>()));
            server.Offline = false;
            server.Entry = null;
            await Assert.Single(page.Items).CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.Equal(Strings.Format("PluginMissingFromCatalog", manifest.Name), page.Status);
            Assert.True(page.CatalogItems.IsEmpty);
            Assert.True(Assert.Single(page.InstalledItems.Cast<PluginRowViewModel>()).ShowCheckForUpdates);
            Assert.Equal(0, server.Downloads);
        }
        finally { await runtime.ShutdownAsync(); }
    });

    private sealed class CatalogHandler : HttpMessageHandler
    {
        public PluginCatalogEntry? Entry { get; set; }
        public bool Offline { get; set; }
        public byte[] Package { get; set; } = [];
        public int Refreshes { get; private set; }
        public int Downloads { get; private set; }
        public TaskCompletionSource CatalogRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task CatalogDelay { get; init; } = Task.CompletedTask;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var catalog = request.RequestUri!.AbsoluteUri == PluginService.CatalogUrl;
            if (catalog)
            {
                Refreshes++;
                CatalogRequested.TrySetResult();
                await CatalogDelay.WaitAsync(cancellationToken);
            }
            else Downloads++;
            if (Offline) throw new HttpRequestException("Offline");
            var bytes = catalog ? JsonSerializer.SerializeToUtf8Bytes(new PluginCatalog { Plugins = Entry is null ? [] : [Entry] }, PluginJson.Options) : Package;
            return new HttpResponseMessage { Content = new ByteArrayContent(bytes) };
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ResetSizeOnlyClearsDimensionsAndSurvivesRestart(bool running) => OnStaAsync(async () =>
    {
        using var service = Service();
        var id = (await InstallClockAsync(service)).Manifest.Id;
        await service.SavePreferredLayoutAsync(id, 100, 80, 160, 296, 150, 120);
        await service.SaveSettingsAsync(id, new Dictionary<string, string> { ["showSeconds"] = "false" });
        await service.SetEnabledAsync(id, running);
        WidgetWindow? widget = null;
        PluginRuntime CreateRuntime() => new(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher,
            (installed, content) => widget = new WidgetWindow(installed, content));
        var runtime = CreateRuntime();
        try
        {
            await runtime.EnsureInitializedAsync();
            if (running)
            {
                Assert.NotNull(widget);
                Assert.InRange(Math.Abs(widget.Width * 166 / 326 - widget.Height), 0, 1);
                Assert.True(widget.Height < 100);
            }
            using var page = new PluginsViewModel(service, runtime, NullAppLogger.Instance, new PluginDialogs(), _ => Task.CompletedTask);
            var row = new PluginRowViewModel(null, Assert.Single(await service.GetInstalledAsync()), page, service, runtime);
            Assert.True(row.ResetSizeCommand.CanExecute(null));
            await row.ResetSizeCommand.ExecuteAsync(null);
            Assert.Equal(running, runtime.IsRunning(id));
            if (running)
            {
                widget!.UpdateLayout();
                Assert.Equal(SizeToContent.WidthAndHeight, widget!.SizeToContent);
                Assert.InRange(widget.ActualWidth, 325, 327);
                Assert.InRange(widget.ActualHeight, 165, 167);
            }
            else Assert.Null(widget);
        }
        finally { await runtime.ShutdownAsync(); }
        var saved = Assert.Single(await service.GetInstalledAsync());
        Assert.Null(saved.Width);
        Assert.Null(saved.Height);
        Assert.Equal((100d, 80d), (saved.Left!.Value, saved.Top!.Value));
        Assert.Equal((150, 120), (saved.LeftPixels!.Value, saved.TopPixels!.Value));
        Assert.Equal("false", saved.Settings["showSeconds"]);
        if (!running) return;
        var restored = CreateRuntime();
        try
        {
            await restored.EnsureInitializedAsync();
            Assert.Equal(SizeToContent.WidthAndHeight, widget!.SizeToContent);
            Assert.InRange(widget.ActualWidth, 325, 327);
        }
        finally { await restored.ShutdownAsync(); }
    });

    [Fact]
    public Task RuntimeCanEnableDisableAndRestoreClockOffline() => OnStaAsync(async () =>
    {
        using var service = Service();
        await InstallClockAsync(service);
        var runtime = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        try
        {
            await runtime.EnsureInitializedAsync();
            Assert.False(runtime.IsRunning("witchdrawer.clock"));
            await runtime.EnableAsync("witchdrawer.clock");
            Assert.True(runtime.IsRunning("witchdrawer.clock"));
            await runtime.DisableAsync("witchdrawer.clock");
            Assert.False(runtime.IsRunning("witchdrawer.clock"));
            Assert.False(Assert.Single(await service.GetInstalledAsync()).Enabled);
            await runtime.EnableAsync("witchdrawer.clock");
        }
        finally { await runtime.ShutdownAsync(); }
        Assert.True(Assert.Single(await service.GetInstalledAsync()).Enabled);
        var restored = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        try
        {
            await restored.EnsureInitializedAsync();
            Assert.True(restored.IsRunning("witchdrawer.clock"));
        }
        finally { await restored.ShutdownAsync(); }
    });

    [Fact]
    public Task DesktopAlignmentUsesVisibleBoxEdgesInBothDirections() => OnStaAsync(async () =>
    {
        var alignment = new DesktopAlignment();
        var widget = new WidgetWindow(new InstalledPlugin { Left = 150, Top = 100 }, new Border());
        var box = new Window { Width = 250, Height = 180, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        var boxDpi = new DpiScale(1.5, 1.5);
        var margin = new Thickness(12);
        var frame = new Rect(0, 0, 375, 270);
        Rect VisibleBox() => DesktopBoxWindow.ComputeVisibleBoundsPixels(frame, margin, boxDpi);
        alignment.Register(box, VisibleBox);
        widget.AttachAlignment(alignment);
        try
        {
            box.Show();
            widget.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var widgetTop = widget.GetVisibleBoundsPixels().Top;
            frame.Location = new Point(650, widgetTop + 25);
            alignment.DragMove(box, () => frame.Y = widgetTop - 15,
                (x, y) => frame.Location = DesktopBoxWindow.ComputeWindowOriginPixels(x, y, margin, boxDpi));
            Assert.Equal(widgetTop, VisibleBox().Top);

            frame.Y += 35;
            var scale = System.Windows.Media.VisualTreeHelper.GetDpi(widget).DpiScaleY;
            widget.MoveWidget(() => widget.Top += 38 / scale);
            Assert.Equal(VisibleBox().Top, widget.GetVisibleBoundsPixels().Top);
        }
        finally { box.Close(); widget.ForceClose(); }
    });

    [Fact]
    public Task DesktopAlignment_ResizingShowsOnlyActiveGuidesAndIgnoresHiddenWindows() => OnStaAsync(async () =>
    {
        var alignment = new DesktopAlignment();
        var source = new Window { Width = 328, Height = 348, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        var target = new Window { Width = 180, Height = 150, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        var bounds = new Rect(100, 100, 328, 348);
        alignment.Register(source, () => bounds);
        alignment.Register(target, () => new Rect(290, 330, 180, 150));
        try
        {
            source.Show();
            target.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var corner = new TodoResize("Corner", new Size(310, 300), bounds, new DpiScale(1, 1));
            var proposed = corner.Propose(40, 30);
            var snap = alignment.PreviewResize(source, proposed, corner.Limits, default);
            Assert.Equal(new Size(352, 332), corner.Resolve(proposed, snap));
            Assert.Equal(2, VisibleGuides().Count());

            var right = new TodoResize("Right", corner.Original, bounds, new DpiScale(1, 1));
            alignment.PreviewResize(source, right.Propose(40, 30), right.Limits, default);
            Assert.Single(VisibleGuides());
            alignment.HideGuides();
            Assert.Empty(VisibleGuides());

            target.Hide();
            alignment.PreviewResize(source, proposed, corner.Limits, snap);
            Assert.Empty(VisibleGuides());
            alignment.PreviewResize(source, bounds, corner.Limits, snap);
            Assert.Empty(VisibleGuides());
        }
        finally { source.Close(); target.Close(); }
    });

    [Fact]
    public Task DesktopAlignmentPreviewsAndSnapsWidgetsBeforeSavingOnlyTheFinalPosition() => OnStaAsync(async () =>
    {
        var alignment = new DesktopAlignment();
        var target = new WidgetWindow(new InstalledPlugin { Left = 100, Top = 70 }, new Border());
        var moving = new WidgetWindow(new InstalledPlugin { Left = 320, Top = 270 }, new TextBlock { Text = "Future widget" });
        target.AttachAlignment(alignment);
        moving.AttachAlignment(alignment);
        var saves = 0;
        moving.LayoutChanged += () => saves++;
        try
        {
            target.Show();
            moving.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var anchor = target.GetVisibleBoundsPixels();
            Assert.False(anchor.IsEmpty);
            moving.MoveWidget(() =>
            {
                moving.Left = target.Left + 3;
                Assert.Single(VisibleGuides());
                Assert.NotEqual(anchor.Left, moving.GetVisibleBoundsPixels().Left);
                Assert.Equal(0, saves);
            });
            Assert.Empty(VisibleGuides());
            Assert.Equal(anchor.Left, moving.GetVisibleBoundsPixels().Left);
            Assert.Equal(anchor.Left, moving.PreferredOriginPixels!.Value.X);
            Assert.Equal(1, saves);

            // A cancelled native drag returns to its starting point.
            moving.MoveWidget(() =>
            {
                var start = moving.Left;
                moving.Left += 3;
                Assert.Single(VisibleGuides());
                moving.Left = start;
            });
            Assert.Empty(VisibleGuides());
            Assert.Equal(1, saves);
            target.Hide();
            moving.MoveWidget(() => moving.Left += 3);
            Assert.NotEqual(anchor.Left, moving.GetVisibleBoundsPixels().Left);
            Assert.Empty(VisibleGuides());
        }
        finally { moving.ForceClose(); target.ForceClose(); }
    });

    private static IEnumerable<GuideLineWindow> VisibleGuides() => PresentationSource.CurrentSources
        .OfType<System.Windows.Interop.HwndSource>().Where(s => s.CheckAccess() && !s.IsDisposed)
        .Select(s => s.RootVisual).OfType<GuideLineWindow>().Where(guide => guide.IsVisible);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WidgetPlacementUsesMonitorWorkArea(bool monitorRemoved) => OnStaAsync(async () =>
    {
        var upperRightMonitor = new Rect(650, 0, 650, 650);
        var lowerLeftMonitor = new Rect(0, 200, 650, 500);
        // The saved origin is in the gap above the left monitor in the staggered layout.
        var workArea = monitorRemoved ? new Rect(0, 0, 650, 700) : lowerLeftMonitor;
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource? layoutRead = null;
        var widget = new WidgetWindow(new InstalledPlugin { Left = 40, Top = 30, Width = 180, Height = 100 },
            new TextBlock { Text = "Test widget" }, (_, _) =>
            {
                layoutRead?.TrySetResult();
                return workArea;
            });
        widget.ContentRendered += (_, _) => rendered.TrySetResult();
        try
        {
            widget.Show();
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            AssertWithinWorkArea();

            if (monitorRemoved)
            {
                workArea = upperRightMonitor;
                layoutRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
                SendMessageW(widget.NativeHandle, 0x007E, 0, 0); // WM_DISPLAYCHANGE
                await layoutRead.Task.WaitAsync(TimeSpan.FromSeconds(3));
                AssertWithinWorkArea();
            }
        }
        finally { widget.ForceClose(); }

        void AssertWithinWorkArea()
        {
            Assert.True(User32Interop.GetWindowRect(widget.NativeHandle, out var nativeRect));
            var bounds = new Rect(new Point(nativeRect.Left, nativeRect.Top), new Point(nativeRect.Right, nativeRect.Bottom));
            Assert.True(workArea.Contains(bounds), $"Widget bounds {bounds} are outside the monitor work area {workArea}.");
        }
    });

    [Fact]
    public Task WidgetRestoresPreferredPositionAfterReconnectAndRestartWhileUndocked() => OnStaAsync(async () =>
    {
        using var service = Service();
        var id = (await InstallClockAsync(service)).Manifest.Id;
        var primary = new Rect(0, 0, 650, 700);
        var secondary = new Rect(650, 0, 650, 650);
        var preferred = new Point(700, 80);
        await service.SavePreferredLayoutAsync(id, 480, 60, 180, 100, (int)preferred.X, (int)preferred.Y);
        var docked = true;
        WidgetWindow? widget = null;
        TaskCompletionSource? renderCompleted = null;
        TaskCompletionSource? layoutCompleted = null;

        PluginRuntime CreateRuntime() => new(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher,
            (installed, content) =>
            {
                widget = new WidgetWindow(installed, content, (handle, preferredPoint) =>
                {
                    layoutCompleted?.TrySetResult();
                    var x = preferredPoint?.X ?? ReadBounds(handle).X;
                    return docked && x >= secondary.Left ? secondary : primary;
                });
                widget.ContentRendered += (_, _) => renderCompleted?.TrySetResult();
                return widget;
            });

        var runtime = CreateRuntime();
        try
        {
            await EnableWidgetAsync(runtime);
            Assert.Equal(preferred, ReadBounds(widget!.NativeHandle).TopLeft);
            await ChangeDisplayAsync(connected: false);
            Assert.True(primary.Contains(ReadBounds(widget.NativeHandle)));
            await ChangeDisplayAsync(connected: true);
            Assert.Equal(preferred, ReadBounds(widget.NativeHandle).TopLeft);
            await ChangeDisplayAsync(connected: false);
            Assert.True(primary.Contains(ReadBounds(widget.NativeHandle)));
        }
        finally { await runtime.ShutdownAsync(); }

        var saved = Assert.Single(await service.GetInstalledAsync());
        Assert.Equal((480d, 60d), (saved.Left!.Value, saved.Top!.Value));
        Assert.Equal(((int)preferred.X, (int)preferred.Y), (saved.LeftPixels!.Value, saved.TopPixels!.Value));

        var restarted = CreateRuntime();
        try
        {
            await EnableWidgetAsync(restarted);
            var restoredBounds = ReadBounds(widget!.NativeHandle);
            Assert.True(primary.Contains(restoredBounds), $"Restored widget {restoredBounds} outside {primary}.");
            await ChangeDisplayAsync(connected: true);
            Assert.Equal(preferred, ReadBounds(widget.NativeHandle).TopLeft);
        }
        finally { await restarted.ShutdownAsync(); }

        async Task EnableWidgetAsync(PluginRuntime target)
        {
            renderCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await target.EnableAsync(id);
            await renderCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        async Task ChangeDisplayAsync(bool connected)
        {
            docked = connected;
            layoutCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            SendMessageW(widget!.NativeHandle, 0x007E, 0, 0); // WM_DISPLAYCHANGE
            await layoutCompleted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            layoutCompleted = null;
        }

        static Rect ReadBounds(nint handle)
        {
            Assert.True(User32Interop.GetWindowRect(handle, out var bounds));
            return new Rect(new Point(bounds.Left, bounds.Top), new Point(bounds.Right, bounds.Bottom));
        }
    });

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hwnd, int message, nint wordParameter, nint longParameter);

    [Fact]
    public Task PerformanceSamplesOffUiAndDisposeStopsItsWorker() => OnStaAsync(async () =>
    {
        using var service = Service();
        var output = ClockOutput.Replace(Path.Combine("Clock", "bin"), Path.Combine("Performance", "bin"), StringComparison.Ordinal);
        var installed = await InstallAsync(service, output, "WitchDrawer.Performance");
        var path = await service.VerifyInstalledAsync(installed);
        var context = new PluginLoadContext(path, installed);
        IWidgetPlugin? widget = null;
        try
        {
            var type = context.LoadEntry(path).GetType(installed.Manifest.EntryType)!;
            widget = Assert.IsAssignableFrom<IWidgetPlugin>(Activator.CreateInstance(type));
            var faults = new List<Exception>();
            var view = widget.CreateView(new WidgetContext(new Dictionary<string, string>(), _ => Task.CompletedTask, faults.Add));
            var texts = Descendants(view).OfType<TextBlock>().ToArray();
            var memory = texts.Single(text => text.Name == "MemoryValue");
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (memory.Text == "—" && faults.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Empty(faults);
            Assert.EndsWith("%", memory.Text);
            Assert.Contains(texts, text => text.Text.Contains("GiB", StringComparison.Ordinal));
            var worker = (Task)type.GetField("_worker", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(widget)!;
            Assert.False(worker.IsCompleted);
            widget.Dispose();
            await worker.WaitAsync(TimeSpan.FromSeconds(5));
            var valueAfterDispose = memory.Text;
            await Task.Delay(100);
            Assert.Equal(valueAfterDispose, memory.Text);
            Assert.Empty(faults);
            Assert.True(worker.IsCompletedSuccessfully);
            widget.Dispose();
        }
        finally { widget?.Dispose(); context.Unload(); }
    });

    [Fact]
    public Task PerformanceRuntimeRestoresThenDisablesWithoutLoadingHostNativeDependency() => OnStaAsync(async () =>
    {
        using var service = Service();
        var output = ClockOutput.Replace(Path.Combine("Clock", "bin"), Path.Combine("Performance", "bin"), StringComparison.Ordinal);
        await InstallAsync(service, output, "WitchDrawer.Performance");
        var runtime = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        try
        {
            await runtime.EnsureInitializedAsync();
            Assert.False(runtime.IsRunning("witchdrawer.performance"));
            await runtime.EnableAsync("witchdrawer.performance");
            Assert.True(runtime.IsRunning("witchdrawer.performance"));
        }
        finally { await runtime.ShutdownAsync(); }
        Assert.True(Assert.Single(await service.GetInstalledAsync()).Enabled);
        var restored = new PluginRuntime(service, NullAppLogger.Instance, Dispatcher.CurrentDispatcher);
        try
        {
            await restored.EnsureInitializedAsync();
            Assert.True(restored.IsRunning("witchdrawer.performance"));
            await restored.DisableAsync("witchdrawer.performance");
            Assert.False(restored.IsRunning("witchdrawer.performance"));
            Assert.False(Assert.Single(await service.GetInstalledAsync()).Enabled);
        }
        finally { await restored.ShutdownAsync(); }
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static Task OnStaAsync(Func<Task> test)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            Exception? failure = null;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try { await test(); }
                catch (Exception exception) { failure = exception; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
            if (failure is null) result.TrySetResult(); else result.TrySetException(failure);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public void Dispose()
    {
        Assert.StartsWith(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "WitchDrawerPluginRuntimeTests")) + Path.DirectorySeparatorChar, Path.GetFullPath(_root));
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
