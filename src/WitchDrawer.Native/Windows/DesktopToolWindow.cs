using System.Runtime.InteropServices;
using static WitchDrawer.Native.Windows.User32Interop;

namespace WitchDrawer.Native.Windows;

/// <summary>
/// Applies the native window behavior used by desktop boxes.
/// </summary>
public sealed class DesktopToolWindow
{
    public const int SystemCommandMessage = 0x0112;

    private const int MouseActivateMessage = 0x0021;
    private const int MouseActivateWithoutActivation = 3;
    private const int CancelModeMessage = 0x001F;
    private const int NonClientLeftButtonUpMessage = 0x00A2;
    private const int NonClientRightButtonUpMessage = 0x00A5;
    private const int NonClientMiddleButtonUpMessage = 0x00A8;
    private const int NonClientXButtonUpMessage = 0x00AC;
    private const int LeftButtonUpMessage = 0x0202;
    private const int RightButtonUpMessage = 0x0205;
    private const int MiddleButtonUpMessage = 0x0208;
    private const int XButtonUpMessage = 0x020C;
    private const int ExitSizeMoveMessage = 0x0232;

    private const int ExtendedStyleIndex = -20;
    private const nint ExtendedStyleAppWindow = 0x00040000;
    private const nint ExtendedStyleToolWindow = 0x00000080;
    private const nint ExtendedStyleNoActivate = 0x08000000;
    private const uint GetWindowOwner = 4;
    private const nint SystemCommandMask = 0xFFF0;
    private const nint SystemCommandMinimize = 0xF020;

    private const uint SetWindowPositionFrameChanged = 0x0020;
    private const uint SetWindowPositionNoOwnerZOrder = 0x0200;
    private const int ShowWithoutActivation = 4;

    private static readonly nint WindowPositionBottom = 1;
    private static readonly nint WindowPositionTop = 0;

    private readonly nint _handle;
    private nint _originalOwner;
    private bool _originalOwnerCaptured;
    private nint _desktopOwner;
    private bool _desktopOwnershipSuspendedForInput;

    public DesktopToolWindow(nint handle)
    {
        if (handle == nint.Zero)
        {
            throw new ArgumentException("A valid window handle is required.", nameof(handle));
        }

        _handle = handle;
    }

    public nint Handle => _handle;

    public bool IsAlive => IsWindow(_handle);

    public bool IsDesktopHosted =>
        _desktopOwner != nint.Zero
        && IsWindow(_desktopOwner)
        && GetWindow(_handle, GetWindowOwner) == _desktopOwner;

    public static int TaskbarCreatedMessage { get; } =
        unchecked((int)RegisterWindowMessageW("TaskbarCreated"));

    public static bool IsShowDesktopShortcutPressed() =>
        IsShowDesktopShortcut(
            IsKeyDown(0x44),
            IsKeyDown(0x5B),
            IsKeyDown(0x5C));

    internal static bool IsShowDesktopShortcut(
        bool dKeyDown,
        bool leftWindowsKeyDown,
        bool rightWindowsKeyDown) =>
        dKeyDown && (leftWindowsKeyDown || rightWindowsKeyDown);

    public static void SendToBottomWithoutActivation(nint windowHandle)
    {
        if (windowHandle == nint.Zero || !IsWindow(windowHandle))
        {
            return;
        }

        SetWindowPos(
            windowHandle,
            WindowPositionBottom,
            0,
            0,
            0,
            0,
            SetWindowPosNoMove
            | SetWindowPosNoSize
            | SetWindowPosNoActivate);
    }

    private static bool IsKeyDown(int virtualKey) =>
        (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    /// <summary>
    /// Resets Progman's last-active-popup entry when it points at a WitchDrawer
    /// desktop box. Shell ownership is required for boxes to survive Win+D, but
    /// the popup entry must point back to Progman so Win+D never activates a box.
    /// The previous foreground window is restored immediately.
    /// </summary>
    public static bool RepairShellLastActivePopup()
    {
        var shellWindow = GetShellWindow();
        var repaired = RepairLastActivePopup(shellWindow);
        var desktopOwner = DesktopShellHost.ResolveOwner(shellWindow);
        if (desktopOwner != shellWindow)
        {
            repaired |= RepairLastActivePopup(desktopOwner);
        }

        return repaired;
    }

    private static bool RepairLastActivePopup(nint shellWindow)
    {
        if (shellWindow == nint.Zero || !IsWindow(shellWindow))
        {
            return false;
        }

        var lastActivePopup = GetLastActivePopup(shellWindow);
        var popupIsValid = lastActivePopup != nint.Zero && IsWindow(lastActivePopup);
        uint popupProcessId = 0;
        if (popupIsValid)
        {
            GetWindowThreadProcessId(lastActivePopup, out popupProcessId);
        }

        if (!ShouldRepairShellLastActivePopup(
                shellWindow,
                lastActivePopup,
                popupIsValid,
                popupProcessId,
                (uint)Environment.ProcessId))
        {
            return false;
        }

        var previousForeground = GetForegroundWindow();
        if (!SetForegroundWindow(shellWindow))
        {
            return false;
        }

        if (previousForeground != nint.Zero
            && previousForeground != shellWindow
            && IsWindow(previousForeground))
        {
            SetForegroundWindow(previousForeground);
        }

        return true;
    }

    internal static bool ShouldRepairShellLastActivePopup(
        nint shellWindow,
        nint lastActivePopup,
        bool popupIsValid,
        uint popupProcessId,
        uint currentProcessId) =>
        shellWindow != nint.Zero
        && lastActivePopup != nint.Zero
        && lastActivePopup != shellWindow
        && (!popupIsValid || popupProcessId == currentProcessId);

    /// <summary>
    /// Marks the window as a tool window so Windows excludes it from Alt+Tab,
    /// attaches it to the desktop shell when available, and puts it at the
    /// bottom of the normal top-level window Z order. WS_EX_NOACTIVATE prevents
    /// a mouse click from activating and briefly raising the box.
    /// </summary>
    public void Configure()
    {
        var extendedStyle = GetWindowLongPtr(_handle, ExtendedStyleIndex);
        extendedStyle |= ExtendedStyleToolWindow | ExtendedStyleNoActivate;
        extendedStyle &= ~ExtendedStyleAppWindow;
        SetWindowLongPtr(_handle, ExtendedStyleIndex, extendedStyle);

        TryAttachToDesktop();
        SendToBottom();
    }

    /// <summary>
    /// Makes the Shell desktop the owner of this top-level WPF window. An owned
    /// window stays visible when Win+D minimizes ordinary top-level windows,
    /// without entering the system-wide topmost band.
    /// </summary>
    public bool TryAttachToDesktop()
    {
        return TryAttachToDesktop(DesktopShellHost.ResolveOwner(GetShellWindow()));
    }

    internal bool TryAttachToDesktop(nint shellWindow)
    {
        if (!IsAlive)
        {
            _desktopOwner = nint.Zero;
            return false;
        }

        if (shellWindow == nint.Zero || !IsWindow(shellWindow))
        {
            RestoreOriginalOwner();
            return false;
        }

        var currentOwner = GetWindow(_handle, GetWindowOwner);
        if (currentOwner == shellWindow)
        {
            _desktopOwner = shellWindow;
            return true;
        }

        if (!_originalOwnerCaptured)
        {
            _originalOwner = currentOwner != nint.Zero && IsWindow(currentOwner)
                ? currentOwner
                : nint.Zero;
            _originalOwnerCaptured = true;
        }

        SetWindowLongPtr(_handle, WindowOwnerIndex, shellWindow);
        if (GetWindow(_handle, GetWindowOwner) != shellWindow)
        {
            RestoreOriginalOwner();
            return false;
        }

        _desktopOwner = shellWindow;
        return true;
    }

    private bool _showingDesktop;

    public void MaintainDesktopOwner()
    {
        if (!IsAlive || _desktopOwnershipSuspendedForInput) return;
        var previousOwner = _desktopOwner;
        if (!TryAttachToDesktop()) return;
        var desktop = DesktopShellHost.UsesLegacyDesktopHost &&
            ForegroundWindowMonitor.IsDesktopWindow(ForegroundWindowMonitor.GetCurrentForegroundWindow());
        if (_desktopOwner == previousOwner && desktop == _showingDesktop) return;
        _showingDesktop = desktop;
        if (desktop) RaiseAboveDesktopSurface();
        else SendToBottom();
    }

    public void RefreshDesktopHostForShowDesktop()
    {
        // Wallpaper/Explorer changes may migrate the view between Progman and
        // WorkerW. Re-resolve on the existing settled foreground event, without
        // polling, showing hidden boxes, or interrupting mouse ownership.
        if (DesktopShellHost.UsesLegacyDesktopHost && !_desktopOwnershipSuspendedForInput)
        {
            TryAttachToDesktop();
            RaiseAboveDesktopSurface();
        }
    }

    /// <summary>
    /// Windows 10's Show Desktop raises a transient WorkerW (the desktop view
    /// migrated out of Progman) above the normal band, which covers boxes
    /// resting at HWND_BOTTOM even though they are owned by the shell. Ordinary
    /// windows are already minimized while Show Desktop is active, so lifting
    /// the box to the top of the normal band keeps it on the visible desktop;
    /// the existing SendToBottom on desktop-foreground exit returns it behind
    /// ordinary windows. SWP_NOOWNERZORDER is required: repositioning an owned
    /// box without it drags the shell owner along and would pull ordinary app
    /// windows back above the desktop. Windows 11 never raises a covering
    /// surface and keeps the Progman path, so it does not enter this branch.
    /// </summary>
    internal void RaiseAboveDesktopSurface()
    {
        if (!IsAlive)
        {
            return;
        }

        SetWindowPos(
            _handle,
            WindowPositionTop,
            0,
            0,
            0,
            0,
            SetWindowPosNoMove
            | SetWindowPosNoSize
            | SetWindowPosNoActivate
            | SetWindowPositionNoOwnerZOrder);
    }

    /// <summary>
    /// Temporarily removes the Shell owner before Windows processes a mouse
    /// activation. Otherwise Explorer can record the clicked box as Progman's
    /// last active popup and make the next Win+D activate that box.
    /// </summary>
    public bool SuspendDesktopOwnershipForMouseInput()
    {
        if (_desktopOwnershipSuspendedForInput)
        {
            return true;
        }

        if (!IsDesktopHosted)
        {
            return false;
        }

        var replacementOwner = _originalOwner != nint.Zero && IsWindow(_originalOwner)
            ? _originalOwner
            : nint.Zero;
        SetWindowLongPtr(_handle, WindowOwnerIndex, replacementOwner);
        if (GetWindow(_handle, GetWindowOwner) == _desktopOwner)
        {
            return false;
        }

        _desktopOwnershipSuspendedForInput = true;
        return true;
    }

    /// <summary>
    /// Reattaches the box after the mouse interaction has fully completed.
    /// Reattaching does not activate the box or change its Z-order band.
    /// </summary>
    public bool RestoreDesktopOwnershipAfterMouseInput(bool isDesktopForeground = false)
    {
        if (!_desktopOwnershipSuspendedForInput)
        {
            return IsDesktopHosted;
        }

        _desktopOwnershipSuspendedForInput = false;
        var restored = TryAttachToDesktop();
        if (restored && !(DesktopShellHost.UsesLegacyDesktopHost && isDesktopForeground))
        {
            SendToBottom();
        }

        return restored;
    }

    public void SendToBottom()
    {
        SetWindowPos(
            _handle,
            WindowPositionBottom,
            0,
            0,
            0,
            0,
            SetWindowPosNoMove
            | SetWindowPosNoSize
            | SetWindowPosNoActivate
            | SetWindowPositionFrameChanged);
    }

    private void RestoreOriginalOwner()
    {
        _desktopOwnershipSuspendedForInput = false;
        _desktopOwner = nint.Zero;
        if (_originalOwnerCaptured && IsAlive)
        {
            var owner = _originalOwner != nint.Zero && IsWindow(_originalOwner)
                ? _originalOwner
                : nint.Zero;
            SetWindowLongPtr(_handle, WindowOwnerIndex, owner);
        }
    }

    /// <summary>
    /// Restores a window minimized directly by the shell without activating it.
    /// </summary>
    public void RestoreWithoutActivation()
    {
        ShowWindow(_handle, ShowWithoutActivation);
    }

    public static bool IsMinimizeSystemCommand(int message, nint command)
    {
        return message == SystemCommandMessage
            && (command & SystemCommandMask) == SystemCommandMinimize;
    }

    public static bool IsMouseActivationMessage(int message) =>
        message == MouseActivateMessage;

    public static bool IsMouseButtonActivation(nint mouseActivateParameter)
    {
        // WM_MOUSEACTIVATE also fires for hover tracking. Only button presses
        // (including double clicks) have a matching release to restore ownership.
        var message = (int)((mouseActivateParameter >> 16) & 0xffff);
        // Both client and non-client button messages are ordered DOWN, UP, DBLCLK.
        return IsButtonUpMessage(message + 1) || IsButtonUpMessage(message - 1);
    }

    /// <summary>
    /// WM_MOUSEACTIVATE result that delivers the mouse input without activating
    /// the desktop box. Returning this explicitly is more reliable than relying
    /// on WS_EX_NOACTIVATE while the Shell owner is temporarily detached.
    /// </summary>
    public static nint GetMouseActivateWithoutActivationResult() =>
        MouseActivateWithoutActivation;

    public static bool IsMouseInteractionCompletionMessage(int message) =>
        message is CancelModeMessage or ExitSizeMoveMessage || IsButtonUpMessage(message);

    private static bool IsButtonUpMessage(int message) =>
        message is NonClientLeftButtonUpMessage
            or NonClientRightButtonUpMessage
            or NonClientMiddleButtonUpMessage
            or NonClientXButtonUpMessage
            or LeftButtonUpMessage
            or RightButtonUpMessage
            or MiddleButtonUpMessage
            or XButtonUpMessage;

    private static nint GetWindowLongPtr(nint windowHandle, int index)
    {
        return nint.Size == 8
            ? GetWindowLongPtr64(windowHandle, index)
            : GetWindowLong32(windowHandle, index);
    }

    private static nint SetWindowLongPtr(nint windowHandle, int index, nint value)
    {
        return nint.Size == 8
            ? SetWindowLongPtr64(windowHandle, index, value)
            : SetWindowLong32(windowHandle, index, value);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern nint GetWindowLong32(nint windowHandle, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern nint GetWindowLongPtr64(nint windowHandle, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern nint SetWindowLong32(nint windowHandle, int index, nint value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern nint SetWindowLongPtr64(nint windowHandle, int index, nint value);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint windowHandle, uint command);

    [DllImport("user32.dll")]
    private static extern nint GetLastActivePopup(nint windowHandle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint windowHandle, out uint processId);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint windowHandle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string messageName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint windowHandle, int command);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}
