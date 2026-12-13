using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using WitchDrawer.Core.Logging;
using WitchDrawer.Native.Windows;

namespace WitchDrawer.App.Infrastructure;

/// <summary>One ordered window group per desktop. Two independent groups would
/// continually move their own windows immediately above the same shell host.</summary>
internal sealed class DesktopLayerCoordinator(Dispatcher dispatcher, IAppLogger logger)
{
    private readonly Dictionary<Window, Action?> _windows = [];
    private DesktopLayerUpdateQueue? _queue;
    private DesktopLayerMonitor? _monitor;
    private nint _host;

    internal void Register(Window window, Action? repairOwner = null)
    {
        if (!DesktopWindowLayer.IsEnabled && repairOwner is null) return;
        _windows.Add(window, repairOwner);
        window.Closed += OnClosed;
        if (_queue is null)
        {
            _queue = new DesktopLayerUpdateQueue(dispatcher, Maintain,
                error => logger.Error(error, "Desktop layer maintenance failed."), minimumIntervalMs: 80);
            try
            {
                _monitor = new DesktopLayerMonitor();
                _monitor.LayerChanged += Request;
            }
            catch (Exception error) { logger.Error(error, "Desktop layer monitoring unavailable."); }
        }
        Request();
    }

    internal void Request() => _queue?.Request();

    internal void ResetHost()
    {
        _host = 0;
        Request();
    }

    private void Maintain()
    {
        if (DesktopWindowLayer.IsEnabled)
        {
            var handles = SnapshotDesktopLayerWindows(_windows.Keys, window => window.Visibility,
                window => new WindowInteropHelper(window).Handle);
            if (handles.Length > 0) _host = DesktopWindowLayer.Maintain(_host, handles);
            return;
        }
        foreach (var (window, repair) in _windows.ToArray())
            if (window.IsVisible) repair?.Invoke();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        var window = (Window)sender!;
        window.Closed -= OnClosed;
        _windows.Remove(window);
        if (_windows.Count > 0) return;
        if (_monitor is not null)
        {
            _monitor.LayerChanged -= Request;
            _monitor.Dispose();
            _monitor = null;
        }
        _queue?.Dispose();
        _queue = null;
        _host = 0;
    }

    internal static nint[] SnapshotDesktopLayerWindows<T>(
        IEnumerable<T> windows, Func<T, Visibility> visibility, Func<T, nint> handle) =>
        windows.Where(window => visibility(window) == Visibility.Visible)
            .Select(handle).Where(value => value != 0).ToArray();
}
