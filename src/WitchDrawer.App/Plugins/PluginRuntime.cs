using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.Views;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Plugins;
using WitchDrawer.PluginSdk;
using WitchDrawer.Native.Windows;

namespace WitchDrawer.App.Plugins;

/// <summary>UI lifecycle only; package and state mutations always go through Core.</summary>
internal sealed class PluginRuntime(PluginService service, IAppLogger logger, Dispatcher dispatcher,
    Func<InstalledPlugin, FrameworkElement, WidgetWindow>? createWindow = null)
{
    private sealed record Session(IWidgetPlugin Plugin, PluginLoadContext Context, WidgetWindow Window, CancellationTokenSource Lifetime);
    private readonly Dictionary<string, Session> _sessions = [];
    private readonly Dictionary<string, string> _errors = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Task? _initialization;
    private bool _closing;
    internal DesktopLayerCoordinator Layer { get; } = new(dispatcher, logger);
    public event Action? Changed;
    internal DesktopAlignment Alignment { get; init; } = new();
    public bool IsRunning(string id) => _sessions.ContainsKey(id);
    public string? GetError(string id) => _errors.GetValueOrDefault(id);

    public Task EnsureInitializedAsync() => _initialization ??= InitializeAsync();
    private async Task InitializeAsync()
    {
        try
        {
            foreach (var plugin in await service.GetInstalledAsync())
            {
                if (_closing) break;
                if (!plugin.Enabled) continue;
                // Let pending input and first-frame layout run between restored widgets.
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (_closing) break;
                try { await EnableCoreAsync(plugin.Manifest.Id, restoring: true); }
                catch (Exception exception)
                {
                    _errors[plugin.Manifest.Id] = exception.GetBaseException().Message;
                    logger.Error(exception, "Plugin startup failed: " + plugin.Manifest.Id);
                    try { await service.SetEnabledAsync(plugin.Manifest.Id, false); }
                    catch (Exception writeException) { logger.Error(writeException, "Failed to disable broken plugin."); }
                }
            }
        }
        catch (Exception exception) { logger.Error(exception, "Failed to restore installed plugins."); }
        Changed?.Invoke();
    }

    public Task EnableAsync(string id) => EnableCoreAsync(id, restoring: false);

    private async Task EnableCoreAsync(string id, bool restoring)
    {
        await _gate.WaitAsync();
        try
        {
            if (_closing || _sessions.ContainsKey(id)) return;
            var installed = (await service.GetInstalledAsync()).SingleOrDefault(p => p.Manifest.Id == id);
            if (restoring && installed?.Enabled != true) return;
            if (installed is null) throw new InvalidOperationException("Plugin is not installed.");
            var path = await service.VerifyInstalledAsync(installed);
            var (context, type) = await Task.Run(() => LoadType(path, installed));
            if (_closing) { context.Unload(); return; }
            IWidgetPlugin? plugin = null;
            WidgetWindow? window = null;
            var lifetime = new CancellationTokenSource();
            var token = lifetime.Token;
            try
            {
                plugin = Measure(id, "Constructor", () => (IWidgetPlugin)Activator.CreateInstance(type)!);
                var settings = new WidgetContext(installed.Settings,
                    values => service.SaveSettingsAsync(id, values, token, installed.Generation),
                    exception => dispatcher.BeginInvoke(() =>
                    {
                        if (_sessions.TryGetValue(id, out var current) && ReferenceEquals(current.Plugin, plugin))
                            FireAndForget.Run(HandleFaultAsync(id, exception), logger, "Plugin fault cleanup failed.");
                    }), () => Strings.Culture);
                var view = Measure(id, "CreateView", () => plugin.CreateView(settings)) ?? throw new InvalidOperationException("Plugin returned no view.");
                window = createWindow?.Invoke(installed, view) ?? new WidgetWindow(installed, view);
                window.AttachAlignment(Alignment);
                window.CloseRequested += () => FireAndForget.Run(DisableAsync(id), logger, "Plugin disable failed.");
                window.LayoutChanged += () => FireAndForget.Run(SaveLayoutAsync(id, window), logger, "Plugin layout save failed.");
                window.DesktopChanged += Layer.Request;
                window.Show();
                _sessions.Add(id, new Session(plugin, context, window, lifetime));
                if (!installed.Enabled) await service.SetEnabledAsync(id, true);
                _errors.Remove(id);
                Layer.Register(window, window.MaintainDesktopOwner);
            }
            catch
            {
                _sessions.Remove(id);
                lifetime.Cancel();
                lifetime.Dispose();
                window?.ForceClose();
                try { if (plugin is not null) DisposePlugin(id, plugin); } catch (Exception exception) { logger.Error(exception, "Plugin dispose failed after startup failure."); }
                context.Unload();
                throw;
            }
        }
        finally { _gate.Release(); Changed?.Invoke(); }
    }

    private static (PluginLoadContext, Type) LoadType(string path, InstalledPlugin installed)
    {
        var context = new PluginLoadContext(path, installed);
        try
        {
            var assembly = context.LoadEntry(path);
            var type = assembly.GetType(installed.Manifest.EntryType, throwOnError: true)!;
            if (!typeof(IWidgetPlugin).IsAssignableFrom(type) || type.IsAbstract || !type.IsPublic || type.GetConstructor(Type.EmptyTypes) is null)
                throw new InvalidOperationException("Plugin entry must be a public IWidgetPlugin with a default constructor.");
            return (context, type);
        }
        catch { context.Unload(); throw; }
    }

    public async Task DisableAsync(string id)
    {
        await _gate.WaitAsync();
        try
        {
            if (_closing) return;
            if (_sessions.TryGetValue(id, out var session))
                await SaveLayoutAsync(id, session.Window);
            // Persist intent before removing the window; an I/O error leaves a usable running widget.
            await service.SetEnabledAsync(id, false);
            Stop(id);
        }
        finally { _gate.Release(); Changed?.Invoke(); }
    }

    public async Task ResetSizeAsync(string id)
    {
        await _gate.WaitAsync();
        try
        {
            if (_closing) return;
            await service.ResetSizeAsync(id);
            if (_sessions.TryGetValue(id, out var session)) session.Window.ResetSize();
        }
        finally { _gate.Release(); }
    }

    private async Task HandleFaultAsync(string id, Exception exception)
    {
        if (_closing) return;
        _errors[id] = exception.GetBaseException().Message;
        logger.Error(exception, "Plugin reported a fault: " + id);
        try { await DisableAsync(id); }
        catch { Stop(id); Changed?.Invoke(); throw; }
    }

    public void ShowSettings(string id)
    {
        var owner = Application.Current.MainWindow;
        if (!_sessions.TryGetValue(id, out var session)) return;
        try
        {
            var view = Measure(id, "CreateSettingsView", session.Plugin.CreateSettingsView);
            if (view is null)
            {
                DialogService.Shared.Notify(Strings.Get("PluginNoSettings"), session.Window.Title, owner);
                return;
            }
            var dialog = new PluginSettingsWindow(session.Window.Title, view) { Owner = owner };
            dialog.ShowDialog();
        }
        catch (Exception exception) { FireAndForget.Run(HandleFaultAsync(id, exception), logger, "Plugin settings fault cleanup failed."); }
    }

    private T Measure<T>(string id, string operation, Func<T> callback)
    {
        var start = Stopwatch.GetTimestamp();
        try { return callback(); }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (elapsed > 1000d / 120)
                logger.Info($"Slow widget callback {id}.{operation} took {elapsed:F2} ms.");
        }
    }

    private void DisposePlugin(string id, IWidgetPlugin plugin) =>
        Measure(id, "Dispose", () => { plugin.Dispose(); return true; });

    private void Stop(string id)
    {
        if (!_sessions.Remove(id, out var session)) return;
        session.Lifetime.Cancel();
        session.Lifetime.Dispose();
        session.Window.ForceClose();
        try { DisposePlugin(id, session.Plugin); }
        catch (Exception exception) { logger.Error(exception, "Plugin dispose failed: " + id); }
        session.Context.Unload(); // Cooperative; locked old packages are cleaned after restart.
    }

    private Task SaveLayoutAsync(string id, WidgetWindow window)
    {
        var origin = window.PreferredOriginDip;
        var pixels = window.PreferredOriginPixels;
        return service.SavePreferredLayoutAsync(id, origin.X, origin.Y,
            window.SizeToContent == SizeToContent.Manual ? window.Width : null,
            window.SizeToContent == SizeToContent.Manual ? window.Height : null,
            pixels?.X, pixels?.Y);
    }

    public async Task ShutdownAsync()
    {
        _closing = true;
        await _gate.WaitAsync();
        try
        {
            foreach (var id in _sessions.Keys.ToArray())
            {
                var window = _sessions[id].Window;
                try { await SaveLayoutAsync(id, window); }
                catch (Exception exception) { logger.Error(exception, "Plugin layout save failed on shutdown."); }
                Stop(id);
            }
        }
        finally { _gate.Release(); }
    }
}
