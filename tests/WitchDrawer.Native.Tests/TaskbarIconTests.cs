using System.Runtime.InteropServices;
using WitchDrawer.Native.Shell;
using WitchDrawer.Native.Windows;

namespace WitchDrawer.Native.Tests;

public sealed class TaskbarIconTests
{
    private const uint Add = 0;
    private const uint Delete = 2;

    [Fact]
    public void ExplorerRestart_AddsTheIconAgainOnlyWhileItIsShown()
    {
        var calls = new List<uint>();
        // The first add fails, as it does when the app starts before the taskbar.
        using var icon = new TaskbarIcon(nint.Zero, "missing.ico", "test", message =>
        {
            calls.Add(message);
            return calls.Count > 1;
        });

        BroadcastTaskbarCreated(icon);
        Assert.Empty(calls);

        icon.Show();
        icon.Show();
        Assert.Equal([Add], calls);

        BroadcastTaskbarCreated(icon);
        Assert.Equal([Add, Delete, Add], calls);

        icon.Hide();
        BroadcastTaskbarCreated(icon);
        Assert.Equal([Add, Delete, Add, Delete], calls);
    }

    private static void BroadcastTaskbarCreated(TaskbarIcon icon) =>
        SendMessageW(icon.MessageWindowHandle, unchecked((uint)DesktopToolWindow.TaskbarCreatedMessage), 0, 0);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);
}
