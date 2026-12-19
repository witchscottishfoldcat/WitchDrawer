using System.Runtime.InteropServices;
using System.Text;
using static WitchDrawer.Native.Windows.User32Interop;

namespace WitchDrawer.Native.Windows;

/// <summary>Maintains desktop windows below applications on both shell hosting paths.</summary>
public static class DesktopWindowLayer
{
    private const uint PreviousWindow = 3; // GW_HWNDPREV
    private const uint WindowOwner = 4; // GW_OWNER
    private const uint NoOwnerZOrder = 0x0200;
    private static readonly nint NotTopmost = -2;

    public static bool IsEnabled => DesktopWindowLayerPolicy.IsEnabled;

    public static void RepairOwnedOrder(IReadOnlyCollection<nint> handles)
    {
        var foreground = ForegroundWindowMonitor.GetCurrentForegroundWindow();
        if (foreground == 0 || ForegroundWindowMonitor.IsDesktopWindow(foreground))
        {
            // Explorer controls the owner chain during Show Desktop.
            return;
        }

        RepairOwnedOrder(DesktopShellHost.ResolveOwner(GetShellWindow()), handles);
    }

    internal static void RepairOwnedOrder(nint owner, IReadOnlyCollection<nint> handles)
    {
        if (owner == 0 || handles.Count == 0) return;

        // Windows 11 keeps persistent shell desktop surfaces (WorkerW) directly
        // above Progman. Owned boxes belong above those surfaces, so skip the
        // shell's desktop band before looking for the owned group.
        var above = GetWindow(owner, PreviousWindow);
        while (above != 0 && IsShellDesktopLayer(owner, above))
        {
            above = GetWindow(above, PreviousWindow);
        }

        // The order among boxes and widgets is immaterial. Leave the contiguous
        // group immediately above the desktop band alone, even if its order changed.
        var raised = new HashSet<nint>(handles);
        while (above != 0 && raised.Remove(above))
        {
            if (raised.Count == 0) return;
            above = GetWindow(above, PreviousWindow);
        }

        // HWND_BOTTOM with SWP_NOOWNERZORDER can hide an owned window behind
        // the desktop. Insert after the first non-member above the group instead.
        if (above == 0) return;
        var insertion = NormalBandInsertion(above);
        foreach (var handle in raised)
        {
            // A click temporarily detaches the owner. Never end that interaction,
            // restore a minimized window or pull Explorer along with the box.
            if (GetWindow(handle, WindowOwner) != owner || !IsWindowVisible(handle) || IsIconic(handle)) continue;
            SetWindowPos(handle, insertion, 0, 0, 0, 0,
                SetWindowPosNoMove | SetWindowPosNoSize | SetWindowPosNoActivate | NoOwnerZOrder);
        }
    }

    // Desktop surfaces Explorer keeps between the shell owner (Progman) and the
    // owned boxes. They are part of the desktop band, not windows that have to
    // stay below the boxes; treating them as foreign leaves every repair
    // unsettled and rewrites Z order on each WM_WINDOWPOSCHANGED.
    private static bool IsShellDesktopLayer(nint owner, nint window)
    {
        var className = new StringBuilder(16);
        if (GetClassNameW(window, className, className.Capacity) <= 0
            || className.ToString() != "WorkerW")
        {
            return false;
        }

        GetWindowThreadProcessId(owner, out var ownerProcess);
        GetWindowThreadProcessId(window, out var windowProcess);
        return ownerProcess != 0 && ownerProcess == windowProcess;
    }

    // Inserting directly after a topmost predecessor would promote the box.
    private static nint NormalBandInsertion(nint above) =>
        above != 0 && (GetWindowLongPtrW(above, -20) & 8) != 0 ? NotTopmost : above;

    public static void Configure(nint handle)
    {
        if (handle == 0 || !IsWindow(handle))
        {
            throw new ArgumentException("A live HWND is required.", nameof(handle));
        }
        var style = GetWindowLongPtrW(handle, -20);
        SetWindowLongPtr(handle, -20, (style | 0x08000080) & ~((nint)0x00040000));
        ClearOwner(handle);
        // Do not change WS_POPUP/WS_CHILD after WPF creates the window.
        SetWindowPos(handle, 0, 0, 0, 0, 0,
            SetWindowPosNoMove | SetWindowPosNoSize | SetWindowPosNoZOrder | SetWindowPosNoActivate | 0x0020);
    }

    public static nint Maintain(nint cachedHost, IEnumerable<nint> handles)
    {
        var shell = GetShellWindow();
        GetWindowThreadProcessId(shell, out var shellProcess);
        GetWindowThreadProcessId(cachedHost, out var cachedProcess);
        var host = cachedHost != 0 && IsWindow(cachedHost) && IsWindowVisible(cachedHost)
            && shellProcess != 0 && shellProcess == cachedProcess && DesktopShellHost.HasDesktopView(cachedHost)
            ? cachedHost
            : DesktopShellHost.ResolveOwner(shell, true, DesktopShellHost.HasDesktopView, DesktopShellHost.FindDesktopWorker);
        if (host == 0 || !IsWindow(host) || !IsWindowVisible(host))
        {
            return 0;
        }
        MaintainAboveHost(host, handles);
        return host;
    }

    // Caller excludes deliberately hidden boxes; never activate, resize or move them.
    internal static void MaintainAboveHost(nint host, IEnumerable<nint> handles)
    {
        var anchor = host;
        foreach (var handle in handles)
        {
            if (handle == 0 || handle == host || !IsWindow(handle))
            {
                continue;
            }
            ClearOwner(handle);
            if (IsIconic(handle) || !IsWindowVisible(handle))
            {
                ShowWindow(handle, 4); // SW_SHOWNOACTIVATE
            }
            var above = GetWindow(anchor, PreviousWindow);
            if (above != handle)
            {
                SetWindowPos(handle, NormalBandInsertion(above), 0, 0, 0, 0,
                    SetWindowPosNoMove | SetWindowPosNoSize | SetWindowPosNoActivate);
            }
            anchor = handle;
        }
    }

    private static void ClearOwner(nint handle)
    {
        if (GetWindow(handle, WindowOwner) != 0)
        {
            SetWindowLongPtr(handle, WindowOwnerIndex, 0);
        }
    }

    public static bool IsLayerChangeMessage(int message, nint wordParameter, nint longParameter) =>
        (message == 0x0005 && wordParameter == 1) // WM_SIZE / SIZE_MINIMIZED
        || (message == 0x0047 && longParameter != 0
            && AffectsDesktopLayer(Marshal.PtrToStructure<WindowPosition>(longParameter).Flags));

    internal static bool AffectsDesktopLayer(uint flags) =>
        (flags & SetWindowPosNoZOrder) == 0 || (flags & 0x0040) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        public nint Window;
        public nint InsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint window, StringBuilder className, int maximumCount);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);
}
