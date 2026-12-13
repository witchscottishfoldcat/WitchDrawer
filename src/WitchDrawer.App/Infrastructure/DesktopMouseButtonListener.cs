using System.Windows.Threading;
using WitchDrawer.Core.Logging;
using WitchDrawer.Native.Windows;

namespace WitchDrawer.App.Infrastructure;

/// <summary>
/// Windows synchronously calls the thread that installed WH_MOUSE_LL even for
/// movement. Keep that thread independent of WPF layout, rendering and hit tests.
/// </summary>
internal sealed class DesktopMouseButtonListener : IAsyncDisposable
{
    private readonly Dispatcher _ui;
    private readonly Action<int, int, uint, GlobalMouseButton> _onPressed;
    private readonly IAppLogger _logger;
    private readonly TaskCompletionSource<Dispatcher?> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _stopping;

    internal Task<Dispatcher?> Started => _started.Task;

    internal DesktopMouseButtonListener(Dispatcher ui, Action<int, int, uint, GlobalMouseButton> onPressed, IAppLogger logger)
    {
        _ui = ui;
        _onPressed = onPressed;
        _logger = logger;
        var thread = new Thread(Run) { IsBackground = true, Name = "WitchDrawer mouse buttons" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void Run()
    {
        try
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var monitor = new GlobalMouseButtonMonitor();
            if (!monitor.IsActive)
            {
                _logger.Info("Global mouse monitoring is unavailable; outside clicks will not clear box selection.");
                return;
            }

            monitor.MouseButtonPressed += QueuePress;
            _started.TrySetResult(dispatcher);
            // The message pump sleeps when idle. Movement never posts work to the UI.
            Dispatcher.Run();
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Desktop mouse monitoring stopped unexpectedly.");
        }
        finally
        {
            _started.TrySetResult(null);
            _stopped.TrySetResult();
        }
    }

    internal void QueuePress(int x, int y, uint timestamp, GlobalMouseButton button)
    {
        if (Volatile.Read(ref _stopping) != 0 || _ui.HasShutdownStarted) return;
        _ui.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            try { _onPressed(x, y, timestamp, button); }
            catch (Exception exception) { _logger.Error(exception, "Failed to process a desktop mouse button."); }
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 0
            && await Started.ConfigureAwait(false) is { HasShutdownStarted: false } dispatcher)
        {
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        }
        await _stopped.Task.ConfigureAwait(false);
    }
}
