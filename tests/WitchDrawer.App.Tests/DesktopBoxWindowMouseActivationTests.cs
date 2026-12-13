using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using WitchDrawer.App.Views;
using WitchDrawer.Native.Windows;

namespace WitchDrawer.App.Tests;

public sealed class DesktopBoxWindowMouseActivationTests
{
    [Theory]
    [InlineData(0x0200, false)] // WM_MOUSEMOVE: active window tracking / hover
    [InlineData(0x00A0, false)] // WM_NCMOUSEMOVE
    [InlineData(0x0201, true)]  // WM_LBUTTONDOWN
    [InlineData(0x0203, true)]  // WM_LBUTTONDBLCLK
    [InlineData(0x0204, true)]  // WM_RBUTTONDOWN
    [InlineData(0x00A7, true)]  // WM_NCMBUTTONDOWN
    [InlineData(0x020B, true)]  // WM_XBUTTONDOWN
    public void MouseActivationHook_DeliversInputWithoutActivatingBox(int mouseMessage, bool suspendsOwner) =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            var window = new Window
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                AllowsTransparency = true, ResizeMode = ResizeMode.NoResize,
                Width = 10, Height = 10, Left = -2000, Top = -2000
            };
            var handle = new WindowInteropHelper(window).EnsureHandle();
            var source = HwndSource.FromHwnd(handle)!;

            // WM_MOUSEACTIVATE needs only _nativeWindow. Bind the production hook
            // to an isolated HWND without constructing the full box UI, an Application
            // singleton, or services that could open user data.
            var receiver = (DesktopBoxWindow)RuntimeHelpers.GetUninitializedObject(typeof(DesktopBoxWindow));
            var native = new DesktopToolWindow(handle);
            typeof(DesktopBoxWindow).GetField("_nativeWindow", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(receiver, native);
            var method = typeof(DesktopBoxWindow).GetMethod("WindowMessageHook", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var hook = (HwndSourceHook)method.CreateDelegate(typeof(HwndSourceHook), receiver);
            try
            {
                if (DesktopWindowLayer.IsEnabled) DesktopWindowLayer.Configure(handle);
                else native.Configure();
                source.AddHook(hook);
                // Windows sends this even with WS_EX_NOACTIVATE when hover activation is enabled.
                var response = SendMessageW(handle, 0x0021, handle, (nint)((mouseMessage << 16) | 1));
                Assert.Equal((nint)3, response); // MA_NOACTIVATE preserves the mouse input.
                Assert.False(window.IsActive);
                if (DesktopWindowLayer.IsEnabled)
                {
                    Assert.Equal(nint.Zero, GetWindow(handle, 4)); // GW_OWNER: no Windows 11 ownership repair.
                }
                else
                {
                    // Hover activation has no matching button-up to reattach the owner.
                    Assert.Equal(!suspendsOwner, native.IsDesktopHosted);
                }
            }
            finally
            {
                source.RemoveHook(hook);
                window.Close();
            }
        });

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint wordParameter, nint longParameter);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);
}
