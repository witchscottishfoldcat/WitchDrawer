using System.Windows.Threading;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Logging;
using WitchDrawer.Native.Windows;

namespace WitchDrawer.App.Tests;

public sealed class DesktopMouseButtonListenerTests
{
    [Fact]
    public void BusyUi_DoesNotBlockTheHookLoop_AndReceivesClicksInOrder() =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            var ui = Dispatcher.CurrentDispatcher;
            var received = new List<(int X, int Y, uint Time, GlobalMouseButton Button, bool OnUi)>();
            var listener = new DesktopMouseButtonListener(ui, (x, y, time, button) =>
            {
                if (x == -100000) received.Add((x, y, time, button, ui.CheckAccess()));
            }, NullAppLogger.Instance);
            try
            {
                var pump = listener.Started.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Assert.NotNull(pump);
                Assert.NotSame(ui.Thread, pump.Thread);

                // Keep the UI thread occupied until the hook thread has queued both
                // notifications and has already processed a subsequent message.
                pump.InvokeAsync(() =>
                {
                    listener.QueuePress(-100000, 20, uint.MaxValue, GlobalMouseButton.Left);
                    listener.QueuePress(-100000, 21, 5, GlobalMouseButton.Right);
                });
                pump.InvokeAsync(() => { }).Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                Assert.Empty(received);
                DrainInput(ui);
                Assert.Equal(2, received.Count);
                Assert.Equal((-100000, 20, uint.MaxValue, GlobalMouseButton.Left, true), received[0]);
                Assert.Equal((-100000, 21, 5u, GlobalMouseButton.Right, true), received[1]);
            }
            finally { Stop(listener); }
        });

    [Fact]
    public void Shutdown_StopsPumpAndDropsQueuedClicks() =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            var ui = Dispatcher.CurrentDispatcher;
            var delivered = false;
            var listener = new DesktopMouseButtonListener(ui, (_, _, _, _) => delivered = true, NullAppLogger.Instance);
            var pump = listener.Started.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            listener.QueuePress(1, 2, 3, GlobalMouseButton.Middle);
            Stop(listener);
            Stop(listener);
            Assert.NotNull(pump);
            Assert.True(pump.HasShutdownFinished);
            DrainInput(ui);
            Assert.False(delivered);
        });

    [Fact]
    public void ImmediateShutdown_DoesNotLeaveAnInputThreadRunning() =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            var listener = new DesktopMouseButtonListener(Dispatcher.CurrentDispatcher, (_, _, _, _) => { }, NullAppLogger.Instance);
            Stop(listener);
            Assert.True(listener.Started.GetAwaiter().GetResult()?.HasShutdownFinished ?? true);
        });

    private static void Stop(DesktopMouseButtonListener listener) =>
        listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

    private static void DrainInput(Dispatcher ui)
    {
        var frame = new DispatcherFrame();
        ui.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}
