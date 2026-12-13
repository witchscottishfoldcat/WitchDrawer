using System.Windows.Threading;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Windows;
using CommunityToolkit.Mvvm.Messaging;
using WitchDrawer.App.Messages;
using WitchDrawer.App.ViewModels;
using WitchDrawer.App.Views;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Services;
using WitchDrawer.Native.Windows;

namespace WitchDrawer.App.Infrastructure;

public sealed partial class DesktopBoxManager : IBoxContentRefreshTarget
{
    private const string BoxPositionSettingPrefix = "BoxPosition:";
    private const string PhysicalPositionPrefix = "px:";
    private const string LayoutBackupSettingPrefix = "LayoutBackup:";
    private const int LayoutBackupVersion = 2;
    private const int LegacyLayoutBackupVersion = 1;
    private const int LayoutBackupSlotCount = 3;
    private const int MaxLayoutBackupPositions = 4096;
    private const char PositionSeparator = ',';

    private readonly DrawerService _drawerService;
    private readonly TodoService _todoService;
    private readonly IFileLauncher _launcher;
    private readonly IShellChangeNotifier _shellChangeNotifier;
    private readonly IAppLogger _logger;
    private readonly BoxVisualStyleStore _boxVisualStyleStore;
    private readonly BoxPositionLockStateStore _boxPositionLockStateStore;
    private readonly Dictionary<Guid, DesktopBoxWindow> _windows = [];
    private readonly ForegroundWindowMonitor? _foregroundWindowMonitor;
    private readonly GlobalMouseButtonMonitor _mouseButtonMonitor;
    private readonly DesktopDoubleClickDetector _desktopDoubleClickDetector = new();
    private readonly Channel<DesktopMouseButtonEvent> _desktopMouseButtonEvents =
        Channel.CreateUnbounded<DesktopMouseButtonEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
    private readonly Task _desktopMouseButtonProcessor;
    private readonly Func<bool> _isDesktopDoubleClickEnabled;
    private readonly HashSet<Guid> _overlapResolutionBoxIds = [];
    private AutoHideSettings _autoHideSettings = AutoHideSettings.Defaults;
    private readonly HashSet<Guid> _autoHideHoveredBoxIds = [];
    private bool _closing;
    private bool _desktopIsForeground;
    private CancellationTokenSource? _foregroundChangeCts;
    private long _showDesktopShortcutObservedUntilTick;
    internal DesktopAlignment Alignment { get; init; } = new();

    public DesktopBoxManager(
        DrawerService drawerService,
        TodoService todoService,
        IFileLauncher launcher,
        IShellChangeNotifier shellChangeNotifier,
        IAppLogger logger,
        BoxVisualStyleStore boxVisualStyleStore,
        BoxPositionLockStateStore boxPositionLockStateStore,
        Func<bool> isDesktopDoubleClickEnabled)
    {
        _drawerService = drawerService;
        _todoService = todoService;
        _launcher = launcher;
        _shellChangeNotifier = shellChangeNotifier;
        _logger = logger;
        _boxVisualStyleStore = boxVisualStyleStore;
        _boxPositionLockStateStore = boxPositionLockStateStore;
        _isDesktopDoubleClickEnabled = isDesktopDoubleClickEnabled;
        if (DesktopWindowLayer.IsEnabled)
        {
            _logger.Info($"Desktop layer policy: event-driven compatibility for Windows 11 Pro for Workstations 23H2; OS={Environment.OSVersion.Version}.");
        }
        else
        {
            _logger.Info($"Desktop layer policy: existing shell ownership; OS={Environment.OSVersion.Version}.");
            _foregroundWindowMonitor = new ForegroundWindowMonitor();
            _foregroundWindowMonitor.ForegroundWindowChanged += OnForegroundWindowChanged;
            _desktopIsForeground = ForegroundWindowMonitor.IsDesktopWindow(
                ForegroundWindowMonitor.GetCurrentForegroundWindow());
            if (!_foregroundWindowMonitor.IsActive)
            {
                _logger.Info("Foreground window monitoring is unavailable; Show Desktop layering may be limited.");
            }
        }

        // 盒子带 WS_EX_NOACTIVATE，点击不激活窗口，桌面点击不会产生 Deactivated
        // 事件，选中框无法自动清除。全局鼠标钩子补上"外部点击"信号。
        _mouseButtonMonitor = new GlobalMouseButtonMonitor();
        _mouseButtonMonitor.MouseButtonDown += OnGlobalMouseButtonDown;
        _mouseButtonMonitor.MouseButtonPressed += OnGlobalMouseButtonPressed;
        // One background consumer preserves click order without blocking the WPF dispatcher.
        _desktopMouseButtonProcessor = Task.Run(ProcessDesktopMouseButtonEventsAsync);
        if (!_mouseButtonMonitor.IsActive)
        {
            _logger.Info("Global mouse monitoring is unavailable; outside clicks will not clear box selection.");
        }

        WeakReferenceMessenger.Default.Register<DesktopBoxManager, BoxLayoutPresetChangedMessage>(
            this,
            static (recipient, message) => recipient.ApplyBoxLayoutPreset(message));
        WeakReferenceMessenger.Default.Register<DesktopBoxManager, BoxPositionLockStateChangedMessage>(
            this,
            static (recipient, message) => recipient.ApplyBoxPositionLockState(message));
        WeakReferenceMessenger.Default.Register<DesktopBoxManager, BoxTitleVisibilityChangedMessage>(
            this,
            static (recipient, message) => recipient.ApplyTitleVisibility(message));
        WeakReferenceMessenger.Default.Register<DesktopBoxManager, BoxFileNameVisibilityChangedMessage>(
            this,
            static (recipient, message) => recipient.ApplyFileNameVisibility(message));
        WeakReferenceMessenger.Default.Register<DesktopBoxManager, BoxHoverRollUpEnabledChangedMessage>(
            this,
            static (recipient, message) => recipient.ApplyHoverRollUpEnabled(message));
        WeakReferenceMessenger.Default.Register<DesktopBoxManager, DrawerSortModeChangedMessage>(
            this,
            static (recipient, message) => recipient.ApplyDrawerSortMode(message));
        WeakReferenceMessenger.Default.Register<DesktopBoxManager, BoxSizeModeChangedMessage>(
            this,
            static (recipient, message) => recipient.ApplyBoxSizeMode(message));
        WeakReferenceMessenger.Default.Register<DesktopBoxManager, AutoHideSettingsChangedMessage>(
            this,
            static (recipient, message) => recipient.ApplyAutoHideSettings(message));
        WeakReferenceMessenger.Default.Register<DesktopBoxManager, IconToolTipModeChangedMessage>(
            this,
            static (recipient, message) => recipient.ApplyIconToolTipMode(message));
    }

    public event EventHandler? DesktopBackgroundDoubleClicked;

    public event EventHandler? ShowDesktopActivated;

    private int _refreshVersion;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    internal void InvalidateRefresh() => Interlocked.Increment(ref _refreshVersion);

    public async Task RefreshAsync(StartupSettingsSnapshot? startupSnapshot = null, Guid? affectedBoxId = null)
    {
        if (_closing)
        {
            return;
        }

        // A later targeted update must not cancel another box's queued metadata update.
        // Full refreshes still supersede earlier work because they cover every box.
        var version = affectedBoxId is null
            ? Interlocked.Increment(ref _refreshVersion)
            : Volatile.Read(ref _refreshVersion);
        await _refreshGate.WaitAsync();
        try
        {
            if (_closing || version != Volatile.Read(ref _refreshVersion))
            {
                return;
            }

            var boxes = await _drawerService.GetBoxesAsync();
            if (_closing || version != Volatile.Read(ref _refreshVersion))
            {
                return;
            }

            var boxIds = boxes.Select(box => box.Id).ToHashSet();

            // 每次刷新重新标记哪些窗口参与重叠消解：只有本次新放置（无存档位置）
            // 或落位时被工作区钳制过（分辨率/显示器变化）的窗口才可被挪动。
            _overlapResolutionBoxIds.Clear();

            var removedHoveredWindow = false;
            foreach (var removedId in _windows.Keys.Where(id => !boxIds.Contains(id)
                         && (affectedBoxId is null || id == affectedBoxId)).ToArray())
            {
                var win = _windows[removedId];
                win.AutoHideHoverEntered -= OnWindowAutoHideHoverEntered;
                win.AutoHideHoverLeft -= OnWindowAutoHideHoverLeft;
                win.DesktopLayerChanged -= QueueDesktopLayerUpdate;
                win.ForceClose();
                _windows.Remove(removedId);
                removedHoveredWindow |= _autoHideHoveredBoxIds.Remove(removedId);
            }
            if (removedHoveredWindow)
            {
                ReevaluateAutoHide();
            }

            StartupBoxItems? initialItems = null;
            if (startupSnapshot is not null && affectedBoxId is null)
            {
                var fileBoxes = boxes.Where(box => box.Type != WitchDrawer.Core.Models.BoxType.Todo
                        && !_windows.ContainsKey(box.Id))
                    .Select(box => box.Id).ToArray();
                if (fileBoxes.Length > 1)
                {
                    try { initialItems = await StartupBoxItems.ReadAsync(_drawerService, fileBoxes); }
                    catch (Exception exception)
                    {
                        _logger.Error(exception, "Startup batch read failed. Loading each box separately.");
                    }
                }
            }

            for (var index = 0; index < boxes.Count; index++)
            {
                if (_closing || version != Volatile.Read(ref _refreshVersion))
                {
                    return;
                }

                var box = boxes[index];
                if (affectedBoxId is not null && box.Id != affectedBoxId) continue;
                var visualStyle = await _boxVisualStyleStore.LoadAsync(
                    box,
                    startupSnapshot: startupSnapshot);
                var isPositionLocked =
                    await _boxPositionLockStateStore.LoadAsync(
                        box.Id,
                        startupSnapshot: startupSnapshot);
                var isNewWindow = false;
                if (!_windows.TryGetValue(box.Id, out var window))
                {
                    isNewWindow = true;
                    var layoutSettings = new DesktopBoxLayoutSettings(
                        box.Type == WitchDrawer.Core.Models.BoxType.Drawer);
                    var savedPreset = startupSnapshot is not null
                        ? startupSnapshot.Get(BoxViewModel.GetLayoutPresetSettingKey(box.Id))
                        : await _drawerService.GetSettingAsync(
                            BoxViewModel.GetLayoutPresetSettingKey(box.Id));
                    layoutSettings.ApplyPresetWithoutCallback(savedPreset);

                    var viewModel = new DesktopBoxViewModel(
                        box,
                        _drawerService,
                        _todoService,
                        _launcher,
                        _shellChangeNotifier,
                        _logger,
                        visualStyle,
                        layoutSettings);
                    await viewModel.LoadTitleVisibilityAsync(startupSnapshot);
                    await viewModel.LoadFileNameVisibilityAsync(startupSnapshot);
                    await viewModel.LoadMappingViewModeAsync(startupSnapshot);
                    await viewModel.LoadMappingListWidthAsync(startupSnapshot);
                    await viewModel.LoadTodoPanelSizeAsync(startupSnapshot);
                    // The persisted drawer height is snapped against the active row height.
                    // Load the file-name row first so a saved 4x4 cover stays 4x4 after restart.
                    await viewModel.LoadDrawerCoverSizeAsync(startupSnapshot);
                    await viewModel.LoadRollUpStateAsync(startupSnapshot);
                    await viewModel.LoadHoverRollUpEnabledAsync(startupSnapshot);
                    await viewModel.LoadSortModeAsync(startupSnapshot);
                    await viewModel.LoadSizeModeAsync(startupSnapshot);

                    await viewModel.RefreshItemsAsync(null, initialItems);
                    if (_closing || version != Volatile.Read(ref _refreshVersion)) return;
                    if (startupSnapshot is not null)
                    {
                        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                        if (_closing || version != Volatile.Read(ref _refreshVersion)) return;
                    }
                    window = new DesktopBoxWindow(viewModel);
                    var requiresOverlapResolution =
                        await PlaceWindowAsync(window, box.Id, index, startupSnapshot);

                    if (startupSnapshot is not null)
                    {
                        // A prepared HWND stays private until it can be shown. A new
                        // refresh or shutdown may have won the race while input ran.
                        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                        if (_closing || version != Volatile.Read(ref _refreshVersion))
                        {
                            window.ForceClose();
                            return;
                        }
                    }
                    _windows.Add(box.Id, window);

                    window.AttachAlignment(Alignment);
                    if (DesktopWindowLayer.IsEnabled) Layer.Register(window);
                    window.DesktopLayerChanged += QueueDesktopLayerUpdate;
                    window.AutoHideHoverEntered += OnWindowAutoHideHoverEntered;
                    window.AutoHideHoverLeft += OnWindowAutoHideHoverLeft;
                    window.ApplyAutoHideState(_autoHideSettings);
                    window.SetPositionChangedCallback(async (id) =>
                    {
                        window.RememberCurrentDisplayPosition();
                        await SavePositionAsync(id);
                    });

                    // 先创建句柄：OnSourceInitialized 里完成挂桌面 + 沉底，
                    // 窗口首次可见时就已经在桌面层，不会先浮在最上层闪一帧再被压回。
                    new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                    window.SetPositionLocked(isPositionLocked);
                    // Configure already lowered the HWND. Show Desktop is the
                    // only case where the initial owner needs another adjustment.
                    if (_desktopIsForeground) window.SetDesktopForeground(true);
                    window.Show();
                    // Collapsed covers need one remeasure after the initial HWND constraint.
                    // File grids already have their items when their first layout runs.
                    if (viewModel.IsDrawerCollapsed) window.ResyncSizeToContent();
                    if (!window.IsMeasureValid || !window.IsArrangeValid) window.UpdateLayout();
                    if (ClampWindowToCurrentWorkArea(window))
                    {
                        requiresOverlapResolution = true;
                    }

                    // Startup SizeChanged events are based on provisional template sizes.
                    // Only future user/content-driven resizes may clamp the live window.
                    window.EnableVisibleBoundsClamping();
                    if (requiresOverlapResolution)
                    {
                        _overlapResolutionBoxIds.Add(box.Id);
                    }
                }
                else
                {
                    window.ViewModel.UpdateBox(box, visualStyle);
                    window.SetPositionLocked(isPositionLocked);
                    window.SetDesktopForeground(_desktopIsForeground);
                }

                // In desktop-layer mode this coalesces into one render-priority pass.
                window.QueueSendToBottom();

                if (isNewWindow)
                {
                    // Each new WPF window builds a large visual tree. Render it and
                    // process input before constructing the next one. Existing-window
                    // refreshes have no such work and should complete without a yield.
                    await Dispatcher.Yield(startupSnapshot is null
                        ? DispatcherPriority.Background
                        : DispatcherPriority.ContextIdle);
                }
            }

            ResolveWindowOverlaps();
            foreach (var window in _windows.Values)
            {
                window.InitializeDisplayPosition();
            }
            if (!DesktopWindowLayer.IsEnabled && DesktopToolWindow.RepairShellLastActivePopup())
            {
                _logger.Info("Reset Progman last-active-popup after attaching desktop boxes.");
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Reloads item lists for existing desktop windows without recreating them.
    /// </summary>
    public async Task RefreshContentAsync(BoxRefreshRequest request)
    {
        // BoxesChanged separately synchronizes the affected window's metadata.
        if (request.PresentationOnly) return;

        if (request.BoxIds is null) await RefreshItemsAsync();
        else foreach (var boxId in request.BoxIds) await RefreshItemsAsync(boxId, request.Revision);
    }

    public async Task RefreshItemsAsync(Guid? affectedBoxId = null, long? revision = null)
    {
        if (_closing)
        {
            return;
        }

        await _refreshGate.WaitAsync();
        try
        {
            if (_closing)
            {
                return;
            }

            if (affectedBoxId is Guid boxId)
            {
                if (_windows.TryGetValue(boxId, out var affectedWindow)
                    && affectedWindow.IsVisible)
                {
                    await affectedWindow.ViewModel.RefreshItemsAsync(revision);
                }

                return;
            }

            foreach (var window in _windows.Values.Where(window => window.IsVisible).ToArray())
            {
                await window.ViewModel.LoadAsync();
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Reattaches desktop boxes after Explorer recreates the Shell desktop.
    /// If Explorer destroyed an owned HWND, remove the stale WPF window and let
    /// the normal refresh path recreate it from persisted box data.
    /// </summary>
    public async Task RecoverDesktopHostsAsync()
    {
        if (_closing)
        {
            return;
        }

        // TaskbarCreated is broadcast as Explorer comes back. Give Progman a
        // short window to finish creating before resolving the new owner HWND.
        if (!DesktopWindowLayer.IsEnabled)
        {
            await Task.Delay(350);
        }
        _layer?.ResetHost();
        if (_closing)
        {
            return;
        }

        var recreateRequired = false;
        var removedHoveredWindow = false;
        foreach (var (boxId, window) in _windows.ToArray())
        {
            if (window.IsNativeWindowAlive)
            {
                window.RefreshDesktopHost();
                window.QueueSendToBottom();
                continue;
            }

            window.AutoHideHoverEntered -= OnWindowAutoHideHoverEntered;
            window.AutoHideHoverLeft -= OnWindowAutoHideHoverLeft;
            window.DesktopLayerChanged -= QueueDesktopLayerUpdate;
            // 外部（Explorer 重建桌面）销毁 HWND 不会触发 WPF Closed，必须显式 ForceClose
            // 让 OnClosed 里的退订/清理执行，否则整棵窗口对象图被静态事件永久引用（僵尸泄漏）。
            window.ForceClose();
            _windows.Remove(boxId);
            removedHoveredWindow |= _autoHideHoveredBoxIds.Remove(boxId);
            recreateRequired = true;
        }

        if (removedHoveredWindow)
        {
            ReevaluateAutoHide();
        }
        if (recreateRequired)
        {
            await RefreshAsync();
        }

        if (!DesktopWindowLayer.IsEnabled && DesktopToolWindow.RepairShellLastActivePopup())
        {
            _logger.Info("Reset Progman last-active-popup after recovering desktop hosts.");
        }
    }

    /// <summary>
    /// Reopens the desktop window for a box that was hidden via its close (X)
    /// button. If the window still exists in memory it is simply shown again;
    /// otherwise a full refresh is triggered so it gets recreated.
    /// </summary>
    /// <returns><see langword="true"/> if a window was shown; <see langword="false"/> otherwise.</returns>
    public async Task<bool> ShowAsync(Guid boxId)
    {
        if (_closing)
        {
            return false;
        }

        if (_windows.TryGetValue(boxId, out var window))
        {
            if (!window.IsVisible)
            {
                await window.ViewModel.LoadAsync();
                window.Show();
                window.RequestDisplayLayoutRecovery();
            }

            window.QueueSendToBottom();
            return true;
        }

        // Window was destroyed (e.g. fully closed) or never created this session:
        // refresh so the box window is recreated for the current box set.
        await RefreshAsync();
        return _windows.TryGetValue(boxId, out var refreshed) && refreshed.IsVisible;
    }

    public async Task ShowAllAsync()
    {
        if (_closing)
        {
            return;
        }

        await _refreshGate.WaitAsync();
        try
        {
            if (_closing)
            {
                return;
            }

            var hiddenWindows = SnapshotHiddenWindows(
                _windows.Values,
                static window => window.IsVisible);
            foreach (var window in hiddenWindows)
            {
                await window.ViewModel.LoadAsync();
                if (_closing)
                {
                    return;
                }

                window.Show();
                window.RequestDisplayLayoutRecovery();
                window.QueueSendToBottom();
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    internal static TWindow[] SnapshotHiddenWindows<TWindow>(
        IEnumerable<TWindow> windows,
        Func<TWindow, bool> isVisible)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(isVisible);
        return windows.Where(window => !isVisible(window)).ToArray();
    }

    public async Task CloseAllAsync()
    {
        _closing = true;
        await SaveAllPositionsAsync();
        foreach (var window in _windows.Values)
        {
            window.AutoHideHoverEntered -= OnWindowAutoHideHoverEntered;
            window.AutoHideHoverLeft -= OnWindowAutoHideHoverLeft;
            window.DesktopLayerChanged -= QueueDesktopLayerUpdate;
            window.ForceClose();
        }

        _windows.Clear();
        var foregroundChangeCts = Interlocked.Exchange(ref _foregroundChangeCts, null);
        foregroundChangeCts?.Cancel();
        foregroundChangeCts?.Dispose();
        if (_foregroundWindowMonitor is not null)
        {
            _foregroundWindowMonitor.ForegroundWindowChanged -= OnForegroundWindowChanged;
            _foregroundWindowMonitor.Dispose();
        }
        _mouseButtonMonitor.MouseButtonDown -= OnGlobalMouseButtonDown;
        _mouseButtonMonitor.MouseButtonPressed -= OnGlobalMouseButtonPressed;
        _mouseButtonMonitor.Dispose();
        _desktopMouseButtonEvents.Writer.TryComplete();
        await _desktopMouseButtonProcessor;

        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    private readonly record struct DesktopMouseButtonEvent(
        int ScreenX,
        int ScreenY,
        uint Timestamp,
        GlobalMouseButton Button,
        bool IsDesktopDoubleClickEnabled);

    internal readonly record struct LayoutBackupPosition(
        Guid BoxId,
        double Left,
        double Top,
        bool IsPhysicalPixels = false);

    public readonly record struct LayoutBackupRestoreResult(
        bool BackupFound,
        int RestoredCount,
        int MissingCount);

    private sealed record LayoutBackupPayload(int Version, LayoutBackupPosition[] Positions);
}
