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
        _windows.Add(window, repairOwner);
        window.Closed += OnClosed;
        if (_queue is null)
        {
            // The owned path verifies adjacency and usually does no writes. Give
            // late raises a short repair window without shortening Win+D settling.
            _queue = new DesktopLayerUpdateQueue(dispatcher, Maintain,
                error => logger.Error(error, "Desktop layer maintenance failed."),
                minimumIntervalMs: DesktopWindowLayer.IsEnabled ? 80 : 16);
            try
            {
                // Shell-owned windows already receive settled foreground changes
                // from DesktopBoxManager. Only observe late external reorders here.
                _monitor = new DesktopLayerMonitor(reorderOnly: !DesktopWindowLayer.IsEnabled);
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
        if (!DesktopWindowLayer.IsEnabled)
        {
            foreach (var (window, repair) in _windows.ToArray())
                if (window.IsVisible) repair?.Invoke();
        }

        var handles = SnapshotDesktopLayerWindows(_windows.Keys, window => window.Visibility,
            window => new WindowInteropHelper(window).Handle);
        if (handles.Length == 0) return;
        if (DesktopWindowLayer.IsEnabled) _host = DesktopWindowLayer.Maintain(_host, handles);
        else DesktopWindowLayer.RepairOwnedOrder(handles);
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
