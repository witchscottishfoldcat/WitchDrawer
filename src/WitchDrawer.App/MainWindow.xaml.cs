using WitchDrawer.Core.Localization;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;
using WitchDrawer.App.Views;
using WitchDrawer.Core.Logging;
using WitchDrawer.Native.HotKeys;
using WitchDrawer.Native.Windows;

namespace WitchDrawer.App;

public partial class MainWindow : Window
{
    private const string InternalDrawerItemDragFormat = "WitchDrawer.DesktopBoxItem";
    private const string BoxListDragFormat = "WitchDrawer.BoxListOrder";
    private const int WmHotKey = 0x0312;
    private const int QuickPanelHotKeyId = 0x5744;

    private readonly Func<QuickPanelWindow> _quickPanelFactory;
    private QuickPanelWindow? _quickPanel;
    private readonly IAppLogger _logger;
    private readonly ApplicationIconDrop _applicationDrop;
    private readonly QuickPanelHotKeySettingsStore _hotKeySettings;
    private QuickPanelHotKey _quickPanelHotKey = QuickPanelHotKey.Default;
    private NativeHotKey? _hotKey;
    private bool _isHotKeyRegistered;
    private bool _isCapturingHotKey;
    private bool _isApplyingHotKey;
    private HwndSource? _source;
    private HwndSource? _traySource;
    private Point? _boxDragStart;
    private BoxViewModel? _boxDragSource;
    private ListBoxItem? _boxDropTarget;
    private bool _isEditorOpacityRefreshQueued;
    private readonly HashSet<int> _recordedLayoutBackupSlots = [];
    public event EventHandler? WindowHidden;
    public event EventHandler? WindowClosing;
    public event EventHandler? DesktopShellRestarted;

    public event EventHandler<int>? RecordLayoutBackupRequested;

    public event EventHandler<int>? RestoreLayoutBackupRequested;

    public event EventHandler<int>? DeleteLayoutBackupRequested;

    public event EventHandler<Guid>? RecallBoxToScreenCenterRequested;

    /// <summary>
    /// Raised when the user asks to reopen a desktop box window (e.g. by
    /// double-clicking its entry in the sidebar list). Carries the box id.
    /// </summary>
    public event EventHandler<Guid>? ReopenBoxRequested;

    internal MainWindow(
        MainViewModel viewModel,
        Func<QuickPanelWindow> quickPanelFactory,
        IAppLogger logger,
        QuickPanelHotKeySettingsStore hotKeySettings,
        bool silentStart = false)
    {
        DataContext = viewModel;
        _quickPanelFactory = quickPanelFactory;
        _logger = logger;
        _applicationDrop = new ApplicationIconDrop(logger, viewModel.ReportStatus);
        PreviewDragLeave += (_, _) => _applicationDrop.Leave();
        _hotKeySettings = hotKeySettings;
        if (!silentStart) InitializeCenter();

        AboutPageView.Logger = _logger;
        Loaded += OnLoaded;
        DpiChanged += OnDpiChanged;
        AppThemeManager.ThemeChanged += OnThemeChanged;
        AppThemeManager.BoxOpacityChanged += OnBoxOpacityChanged;
        AppThemeManager.DesktopBoxAppearanceChanged += OnDesktopBoxAppearanceChanged;
        ViewModel.Settings.PropertyChanged += OnViewModelPropertyChanged;
    }

    // Bind the saved shortcut only after recovery and the startup settings read.
    // Silent launches keep a message receiver without constructing the visual tree.
    internal void InitializeMessageSource(QuickPanelHotKey quickPanelHotKey)
    {
        _quickPanelHotKey = quickPanelHotKey;
        if (Content is null)
        {
            // A hidden top-level HWND receives the hotkey and TaskbarCreated
            // broadcasts without loading the control center or its resources.
            _traySource = new HwndSource(new HwndSourceParameters("WitchDrawer.Tray")
            {
                WindowStyle = 0,
                Width = 0,
                Height = 0
            });
            AttachMessageSource(_traySource);
        }
        else
        {
            new WindowInteropHelper(this).EnsureHandle();
        }
    }

    private bool _forceClosing;

    public void MinimizeToTray()
    {
        Hide();
        WindowHidden?.Invoke(this, EventArgs.Empty);
    }

    public void RestoreFromTray()
    {
        if (Content is null) InitializeCenter();
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    internal void SendBehindDesktop()
    {
        if (!IsVisible)
        {
            return;
        }

        DesktopToolWindow.SendToBottomWithoutActivation(
            new WindowInteropHelper(this).Handle);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_forceClosing)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        MinimizeToTray();
    }

    public void ForceClose()
    {
        _forceClosing = true;
        Close();
    }

    public MainViewModel ViewModel => (MainViewModel)DataContext;

    /// <summary>
    /// 快捷面板窗口延迟到首次热键触发时才构建：它的 BAML 初始化与样式解析
    /// 不属于启动关键路径，提前构建只会加长主窗口出现前的无响应时间。
    /// </summary>
    private QuickPanelWindow GetQuickPanel() => _quickPanel ??= _quickPanelFactory();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (_traySource is null)
            AttachMessageSource(HwndSource.FromHwnd(new WindowInteropHelper(this).Handle));
    }

    private void AttachMessageSource(HwndSource source)
    {
        try
        {
            _source = source;
            source.AddHook(WndProc);
            _hotKey = new NativeHotKey(source.Handle, QuickPanelHotKeyId);
            RegisterInitialHotKey();
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to register quick panel hotkey.");
            _isHotKeyRegistered = false;
            UpdateHotKeyUi(GetHotKeyErrorText(exception));
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= OnLoaded;
        DpiChanged -= OnDpiChanged;
        AppThemeManager.ThemeChanged -= OnThemeChanged;
        AppThemeManager.BoxOpacityChanged -= OnBoxOpacityChanged;
        AppThemeManager.DesktopBoxAppearanceChanged -= OnDesktopBoxAppearanceChanged;
        CompositionTarget.Rendering -= OnEditorAppearanceFrame;
        ViewModel.Settings.PropertyChanged -= OnViewModelPropertyChanged;
        _source?.RemoveHook(WndProc);
        _hotKey?.Dispose();
        _traySource?.Dispose();
        _quickPanel?.ForceClose();
        WindowClosing?.Invoke(this, EventArgs.Empty);
        base.OnClosed(e);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateIconDisplayMetrics(VisualTreeHelper.GetDpi(this));
        ApplyThemeAppearance();
    }

    private void OnDpiChanged(object sender, DpiChangedEventArgs e)
    {
        UpdateIconDisplayMetrics(e.NewDpi);
    }

    private void UpdateIconDisplayMetrics(DpiScale dpi)
    {
        ViewModel.UpdateIconDisplayMetrics(dpi.DpiScaleX, dpi.DpiScaleY);
    }

    private void OnThemeChanged(object? sender, AppTheme theme)
    {
        ApplyThemeAppearance();
    }

    private void OnBoxOpacityChanged(object? sender, ThemeBoxOpacityChangedEventArgs e)
    {
        if (e.Theme != AppThemeManager.CurrentTheme || !ViewModel.Settings.EditorFollowsBoxOpacity)
        {
            return;
        }

        QueueEditorOpacityRefresh();
    }

    private void OnDesktopBoxAppearanceChanged(object? sender, AppTheme theme)
    {
        if (theme == AppThemeManager.CurrentTheme && ViewModel.Settings.EditorFollowsBoxOpacity)
            QueueEditorOpacityRefresh();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            UpdateHotKeyUi(Strings.Get("ClickToChange"));
            for (var slot = 1; slot <= 3; slot++)
                SetLayoutBackupSlotState(slot, _recordedLayoutBackupSlots.Contains(slot));
        }
        if (e.PropertyName == nameof(SettingsViewModel.EditorFollowsBoxOpacity))
        {
            QueueEditorOpacityRefresh();
        }
    }

    private void QueueEditorOpacityRefresh()
    {
        if (_isEditorOpacityRefreshQueued)
        {
            return;
        }

        _isEditorOpacityRefreshQueued = true;
        CompositionTarget.Rendering += OnEditorAppearanceFrame;
    }

    private void OnEditorAppearanceFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnEditorAppearanceFrame;
        _isEditorOpacityRefreshQueued = false;
        RefreshEditorOpacityResources();
    }

    private void ApplyThemeAppearance()
    {
        CompositionTarget.Rendering -= OnEditorAppearanceFrame;
        _isEditorOpacityRefreshQueued = false;
        AppThemeManager.ApplyToWindow(this);
        RefreshEditorOpacityResources();
    }

    private void RefreshEditorOpacityResources()
    {
        if (ViewModel.Settings.EditorFollowsBoxOpacity)
        {
            AppThemeManager.ApplyEditorOpacityResources(Resources);
            return;
        }

        AppThemeManager.ClearEditorOpacityResources(Resources);
    }

    private async void OnChangeDataDirectoryClick(object sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Strings.Get("ChooseANewDataFolderUseAnEmptyFolder")
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var targetDirectory = dialog.FolderName;
        if (string.Equals(
                Path.GetFullPath(targetDirectory),
                Path.GetFullPath(viewModel.Maintenance.CurrentDataDirectory),
                StringComparison.OrdinalIgnoreCase))
        {
            DialogService.Shared.Notify(
                Strings.Get("TheSelectedFolderIsAlreadyTheCurrentDataFolder"),
                Strings.Get("DataStorage"));
            return;
        }

        var confirm = DialogService.Shared.Confirm(
            Strings.Format("CopyDataFromNNNtoNNNRestart", viewModel.Maintenance.CurrentDataDirectory, targetDirectory),
            Strings.Get("MoveDataStorage"));
        if (!confirm)
        {
            return;
        }

        try
        {
            await viewModel.Maintenance.MigrateDataDirectoryAsync(targetDirectory);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Data directory migration failed.");
            DialogService.Shared.Notify(
                Strings.Get("DataMigrationFailedN") + exception.Message,
                Strings.Get("DataStorage"));
            return;
        }

        DialogService.Shared.Notify(
            Strings.Get("DataMigrationIsCompleteClickOKToRestartWitchDrawer"),
            Strings.Get("MigrationComplete"));

        // 交给 App 统一编排：布置"等本进程退出后再启动"的辅助进程，然后走完整关闭流程。
        if (Application.Current is App app)
        {
            await app.RestartApplicationAsync();
            return;
        }

        _forceClosing = true;
        Application.Current.Shutdown();
    }

    private void OnShellHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnMinimizeClicked(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private nint WndProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == DesktopToolWindow.TaskbarCreatedMessage)
        {
            _ = Dispatcher.BeginInvoke(
                new Action(() => DesktopShellRestarted?.Invoke(this, EventArgs.Empty)));
        }

        if (message == WmHotKey && wParam.ToInt32() == QuickPanelHotKeyId)
        {
            handled = true;
            FireAndForget.Run(
                Dispatcher.InvokeAsync(() => GetQuickPanel().ToggleAsync()).Task.Unwrap(),
                _logger,
                "Failed to toggle the quick panel.");
        }

        return nint.Zero;
    }

    private void OnBoxesMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        // Double-clicking a sidebar entry reopens (shows + focuses) the
        // corresponding desktop box window — the only way back from the
        // window's close (X) -> Hide() behavior short of restarting the app.
        if (e.OriginalSource is not DependencyObject source
            || sender is not ItemsControl items)
        {
            return;
        }

        var container = ItemsControl.ContainerFromElement(items, source) as FrameworkElement;
        if (container?.DataContext is BoxViewModel box)
        {
            ReopenBoxRequested?.Invoke(this, box.Id);
        }
    }

    private async void OnMainItemsPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || MainItemsList.SelectedItem is not DrawerItemViewModel item)
        {
            return;
        }

        e.Handled = true;
        await ViewModel.DeleteItemCommand.ExecuteAsync(item);
        MainItemsList.Focus();
    }

    private void OnCreateBoxClicked(object sender, RoutedEventArgs e)
    {
        CreateBoxPopup.IsOpen = true;
    }

    private async void OnCreateNormalBoxClicked(object sender, RoutedEventArgs e)
    {
        CreateBoxPopup.IsOpen = false;
        await ViewModel.CreateNormalBoxCommand.ExecuteAsync(null);
    }

    private async void OnCreateMappingBoxClicked(object sender, RoutedEventArgs e)
    {
        CreateBoxPopup.IsOpen = false;
        await ViewModel.CreateMappingBoxCommand.ExecuteAsync(null);
    }

    private void OnMainItemsViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (MainItemsList is null) return;
        const double rowHeight = 48;
        // Fill the available space with complete rows, so the last filename
        // and its path are never cut in half by the viewport.
        MainItemsList.MaxHeight = e.NewSize.Height >= rowHeight
            ? Math.Floor(e.NewSize.Height / rowHeight) * rowHeight
            : double.PositiveInfinity;
    }

    private SettingsPageView? _settingsPage;
    private string _hotKeyStatus = Strings.Get("ClickToChange");

    private void OnSettingsPageCreated(object? sender, FrameworkElement content)
    {
        var page = _settingsPage = (SettingsPageView)content;
        page.LayoutBackup.RecordedSlots = _recordedLayoutBackupSlots;
        page.QuickPanelHotKeyButton.Click += OnQuickPanelHotKeyButtonClick;
        page.QuickPanelHotKeyButton.PreviewKeyDown += OnQuickPanelHotKeyPreviewKeyDown;
        page.QuickPanelHotKeyButton.LostKeyboardFocus += OnQuickPanelHotKeyLostKeyboardFocus;
        page.ChangeDataDirectoryButton.Click += OnChangeDataDirectoryClick;
        page.LayoutBackup.RecordLayoutBackupRequested += (_, slot) => RecordLayoutBackupRequested?.Invoke(this, slot);
        page.LayoutBackup.RestoreLayoutBackupRequested += (_, slot) => RestoreLayoutBackupRequested?.Invoke(this, slot);
        page.LayoutBackup.DeleteLayoutBackupRequested += (_, slot) => DeleteLayoutBackupRequested?.Invoke(this, slot);
        UpdateHotKeyUi(_hotKeyStatus);
        for (var slot = 1; slot <= 3; slot++)
            page.LayoutBackup.SetLayoutBackupSlotState(slot, _recordedLayoutBackupSlots.Contains(slot));
    }

    internal void SetLayoutBackupSlotState(int slot, bool hasBackup)
    {
        if (slot is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(slot));
        if (hasBackup) _recordedLayoutBackupSlots.Add(slot);
        else _recordedLayoutBackupSlots.Remove(slot);
        _settingsPage?.LayoutBackup.SetLayoutBackupSlotState(slot, hasBackup);
    }

    private void InitializeCenter()
    {
        InitializeComponent();
        UpdateHotKeyUi(_hotKeyStatus);
        BoxToolbar.Logger = _logger;
        BoxToolbar.ReopenBoxRequested += (_, id) => ReopenBoxRequested?.Invoke(this, id);
        BoxToolbar.RecallBoxToScreenCenterRequested += (_, id) => RecallBoxToScreenCenterRequested?.Invoke(this, id);
    }

    private void OnMainWindowPreviewMouseDown(object sender, MouseButtonEventArgs e) =>
        BoxToolbar?.HandleOutsideClick(e);

    private void OnMainWindowDeactivated(object? sender, EventArgs e)
    {
        BoxToolbar?.CloseBoxPopups();
    }

    private async void OnCreateDrawerBoxClicked(object sender, RoutedEventArgs e)
    {
        CreateBoxPopup.IsOpen = false;
        await ViewModel.CreateDrawerBoxCommand.ExecuteAsync(null);
    }

    private async void OnCreateTodoBoxClicked(object sender, RoutedEventArgs e)
    {
        CreateBoxPopup.IsOpen = false;
        await ViewModel.CreateTodoBoxCommand.ExecuteAsync(null);
    }
}
