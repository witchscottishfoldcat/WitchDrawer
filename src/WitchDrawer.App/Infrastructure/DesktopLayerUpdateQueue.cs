using System.Windows.Threading;

namespace WitchDrawer.App.Infrastructure;

/// <summary>Coalesces event bursts on the UI dispatcher; a burst may schedule one trailing repair, with no idle polling.</summary>
internal sealed class DesktopLayerUpdateQueue(
    Dispatcher dispatcher, Action update, Action<Exception> onError, int minimumIntervalMs = 0) : IDisposable
{
    private int _queued;
    private int _disposed;
    private bool _updating;
    private long _nextUpdate;
    private DispatcherTimer? _deferred;

    public void Request()
    {
        if (Volatile.Read(ref _disposed) != 0 || dispatcher.HasShutdownStarted
            || (dispatcher.CheckAccess() && _updating)
            || Interlocked.Exchange(ref _queued, 1) != 0)
        {
            return;
        }

        try
        {
            _ = dispatcher.BeginInvoke(DispatcherPriority.Background, Drain);
        }
        catch (InvalidOperationException exception)
        {
            Volatile.Write(ref _queued, 0);
            if (!dispatcher.HasShutdownStarted && Volatile.Read(ref _disposed) == 0)
            {
                onError(exception);
            }
        }
    }

    private void Drain()
    {
        // Keep at most one trailing repair for an event burst. No idle polling.
        var remaining = _nextUpdate - Environment.TickCount64;
        if (minimumIntervalMs > 0 && remaining > 0 && Volatile.Read(ref _disposed) == 0)
        {
            _deferred = new DispatcherTimer(TimeSpan.FromMilliseconds(remaining),
                DispatcherPriority.Background, OnDeferred, dispatcher);
            return;
        }
        Volatile.Write(ref _queued, 0);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _updating = true;
        try
        {
            update();
        }
        catch (Exception exception)
        {
            onError(exception);
        }
        finally
        {
            _nextUpdate = Environment.TickCount64 + minimumIntervalMs;
            _updating = false;
        }
    }

    private void OnDeferred(object? sender, EventArgs e)
    {
        _deferred?.Stop();
        _deferred = null;
        Drain();
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _deferred?.Stop();
    }
}
