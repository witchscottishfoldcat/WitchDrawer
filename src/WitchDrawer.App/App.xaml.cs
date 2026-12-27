using WitchDrawer.App.Localization;
using System.Globalization;
using WitchDrawer.Core.Localization;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;
using WitchDrawer.App.Views;
using WitchDrawer.Core;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;
using WitchDrawer.Core.Plugins;
using WitchDrawer.App.Plugins;
using WitchDrawer.Native.Files;
using WitchDrawer.Native.Shell;
using WitchDrawer.Native.Windows;
using static WitchDrawer.Native.Shell.NativePopupMenu;
using static WitchDrawer.Native.Windows.User32Interop;

namespace WitchDrawer.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\WitchDrawer.SingleInstance";
    private const string SingleInstancePipeName = "WitchDrawer.SingleInstance";
    private const string ActivateInstanceCommand = "activate";
    private const string ThemeSettingKey = "Theme";

    private Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _singleInstancePipeCts;
    private TaskbarIcon? _taskbarIcon;
    private MainWindow? _mainWindow;
    private DesktopBoxManager? _desktopBoxManager;
    private BoxContentSyncCoordinator? _contentSync;
    private TaskCompletionSource<DesktopBoxManager>? _desktopReady;
    private IAppLogger? _logger;
    private int _shutdownStarted;
    private PluginService? _pluginService;
    private PluginRuntime? _pluginRuntime;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        LocalizationProvider.Instance.Apply(AppLanguage.Resolve(null, CultureInfo.CurrentUICulture));

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var silentStart = StartupLaunchPolicy.IsSilent(e.Args);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            if (StartupLaunchPolicy.ShouldActivateExistingInstance(e.Args))
            {
                await SignalExistingInstanceAsync();
            }

            Shutdown(0);
            return;
        }

        var desktopReady = new TaskCompletionSource<DesktopBoxManager>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _desktopReady = desktopReady;
        try
        {
            var startupStarted = Stopwatch.GetTimestamp();
            // 目录创建、可写性探测和旧日志清理可能访问慢盘，整体放在后台。
            // 计时从访问数据路径前开始，包含 SQLite WAL 旁路文件所需的可写校验。
            var (paths, logger, isElevated) = await Task.Run(() =>
            {
                var paths = AppPaths.ForCurrentUser();
                var logger = new FileAppLogger(paths.LogsDirectory);
                var isElevated = false;
                try
                {
                    isElevated = ProcessElevation.IsCurrentProcessElevated();
                }
                catch (Win32Exception exception)
                {
                    // Elevation is informational; a failed check must not block startup.
                    logger.Error(exception, "Failed to inspect process elevation.");
                }
                if (isElevated)
                {
                    logger.Info("Running elevated. Windows restricts file drops from unelevated windows.");
                }
                return (paths, logger, isElevated);
            });
            _logger = logger;
            UnhandledExceptionLogging.Attach(logger);
            if (Volatile.Read(ref _shutdownStarted) != 0)
            {
                await logger.DisposeAsync();
                return;
            }
            var startupTimer = new StartupTimer(logger, startupStarted);
            using var uiStallMonitor = new UiThreadStallMonitor(logger);
            startupTimer.Mark("日志与数据路径就绪");
            var desktopIntegration = new WindowsDesktopIntegration();
            try
            {
                await desktopIntegration.MigrateLegacyStartupShortcutsAsync();
            }
            catch (Exception exception)
            {
                logger.Error(exception, "Failed to migrate legacy startup shortcuts.");
            }

            startupTimer.Mark("启动快捷方式迁移完成");
            var repository = new DrawerRepository(paths.DatabasePath, logger);
            var changes = new BoxChangeNotifier(logger);
            var drawerService = new DrawerService(paths, repository, changes,
                new WindowsAuthorizedFileMover(ConfirmSilentMove), WindowsRenameSource.TryOpen);
            var launcher = new ShellFileLauncher();
            var shellChangeNotifier = new ShellChangeNotifierService();
            var todoService = new TodoService(repository, changes: changes);
            var updateService = new UpdateService(logger, new WindowsUpdateInstaller());
            await updateService.CleanupLegacyUpdaterArtifactsAsync();
            var quickPanelHotKeySettings = new QuickPanelHotKeySettingsStore(drawerService.Settings);
            var boxVisualStyleStore = new BoxVisualStyleStore(drawerService.Settings, logger);
            var boxPositionLockStateStore =
                new BoxPositionLockStateStore(drawerService.Settings, logger);
            var autoHideSettingsStore = new AutoHideSettingsStore(drawerService.Settings);
            var storageLocationStore = StorageLocationStore.ForCurrentUser();
            var dataStorageMigrationService =
                new DataStorageMigrationService(paths, repository, storageLocationStore);

            logger.Info("Data directory: " + paths.RootDirectory);
            logger.Info("Database path: " + paths.DatabasePath);

            // 数据初始化（恢复未完成操作 → 修复存储路径 → 默认盒子检查）整体在后台线程；
            // 随后用一次数据库查询生成全部启动设置的快照，主窗口与桌面盒子共享。
            // 界面构建与数据库恢复并行，显示窗口和注册热键前等待恢复完成。
            var startupState = InitializeDataAndLoadStartupStateAsync(drawerService, quickPanelHotKeySettings);

            var quickPanelViewModel = new QuickPanelViewModel(
                drawerService,
                launcher,
                logger,
                boxVisualStyleStore);
            var operations = new UiOperationState(logger);
            var settings = new SettingsViewModel(drawerService.Settings, logger,
                desktopIntegration, autoHideSettingsStore, operations);
            var updates = new UpdateViewModel(updateService, logger, operations,
                ConfirmUpdateAsync, PerformShutdownAsync);
            var archive = new ArchiveViewModel(drawerService, todoService, logger, operations);
            var maintenance = new MaintenanceViewModel(paths, dataStorageMigrationService,
                new DiagnosticLogExportService(paths), logger, operations);
            var mainViewModel = new MainViewModel(drawerService, todoService, launcher,
                shellChangeNotifier, logger, boxVisualStyleStore, boxPositionLockStateStore,
                settings, updates, archive, maintenance, operations);
            _pluginService = new PluginService(paths, typeof(App).Assembly.GetName().Version!,
                Path.Combine(AppContext.BaseDirectory, "plugins", "catalog.json"), logger);
            var alignment = new DesktopAlignment();
            _pluginRuntime = new PluginRuntime(_pluginService, logger, Dispatcher) { Alignment = alignment };
            mainViewModel.Plugins = new PluginsViewModel(_pluginService, _pluginRuntime, logger, DialogService.Shared, ExternalLinkLauncher.OpenAsync);
            _mainWindow = new MainWindow(
                mainViewModel,
                () => new QuickPanelWindow(quickPanelViewModel),
                logger,
                quickPanelHotKeySettings,
                silentStart);
            startupTimer.Mark("主窗口构建完成");
            var (startupSettings, quickPanelHotKey) = await startupState;
            startupTimer.Mark($"启动数据与设置就绪（{startupSettings.Count} 项，单次查询）");
            LocalizationProvider.Instance.Apply(AppLanguage.Resolve(
                startupSettings.Get(AppLanguage.SettingKey), CultureInfo.CurrentUICulture));
            AppThemeManager.Apply(LoadSavedTheme(startupSettings));

            // Give the dispatcher a turn between parsing BAML, creating the native
            // window and performing its first layout. No partially initialized UI is shown.
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (Volatile.Read(ref _shutdownStarted) != 0) return;
            _mainWindow.InitializeMessageSource(quickPanelHotKey);
            startupTimer.Mark("窗口消息源就绪");
            var refreshCoordinator = new StartupBoxRefreshCoordinator();
            mainViewModel.LeftoverFilesFound += (_, message) =>
                DialogService.Shared.Notify(message, Strings.Get("DeleteBox"));

            // 这些事件处理器是 async void：刷新期间的异常（如 SQLite 写入失败）会直接逃出
            // 成为进程级未处理异常，必须就地捕获记录。
            mainViewModel.BoxesChanged += async (_, change) =>
            {
                if (!refreshCoordinator.ShouldRefreshNow())
                {
                    if (refreshCoordinator.HasPendingRefresh)
                    {
                        // The startup settings snapshot predates this box change.
                        // Stop the snapshot refresh and replay from live settings.
                        _desktopBoxManager?.InvalidateRefresh();
                    }
                    return;
                }

                await GuardRefreshAsync(
                    async () => await (await desktopReady.Task).RefreshAsync(affectedBoxId: change.BoxId),
                    "RefreshAsync",
                    logger);
            };
            _mainWindow.ReopenBoxRequested += async (_, boxId) =>
                await GuardRefreshAsync(
                    async () => { await (await desktopReady.Task).ShowAsync(boxId); },
                    "ShowAsync",
                    logger);
            _mainWindow.RecordLayoutBackupRequested += async (_, slot) =>
                await GuardRefreshAsync(
                    async () =>
                    {
                        var count = await (await desktopReady.Task).RecordLayoutBackupAsync(slot);
                        _mainWindow.SetLayoutBackupSlotState(slot, hasBackup: true);
                        mainViewModel.ReportStatus(Strings.Format("SavedBoxesToLayoutBackupSlot", count, slot));
                    },
                    "RecordLayoutBackupAsync",
                    logger);
            _mainWindow.RestoreLayoutBackupRequested += async (_, slot) =>
                await GuardRefreshAsync(
                    async () =>
                    {
                        var result = await (await desktopReady.Task).RestoreLayoutBackupAsync(slot);
                        if (!result.BackupFound)
                        {
                            _mainWindow.SetLayoutBackupSlotState(slot, hasBackup: false);
                            mainViewModel.ReportStatus(Strings.Format("LayoutBackupSlotIsEmptyOrUnavailable", slot));
                            return;
                        }

                        var missingText = result.MissingCount > 0
                            ? Strings.Format("SkippedDeletedBoxes", result.MissingCount)
                            : string.Empty;
                        mainViewModel.ReportStatus(
                            Strings.Format("RestoredBoxesFromLayoutBackupSlot", slot, result.RestoredCount, missingText));
                    },
                    "RestoreLayoutBackupAsync",
                    logger);
            _mainWindow.DeleteLayoutBackupRequested += async (_, slot) =>
                await GuardRefreshAsync(
                    async () =>
                    {
                        var deleted = await (await desktopReady.Task).DeleteLayoutBackupAsync(slot);
                        _mainWindow.SetLayoutBackupSlotState(slot, hasBackup: false);
                        mainViewModel.ReportStatus(
                            deleted
                                ? Strings.Format("DeletedLayoutBackupSlot", slot)
                                : Strings.Format("LayoutBackupSlotIsAlreadyEmpty", slot));
                    },
                    "DeleteLayoutBackupAsync",
                    logger);
            _mainWindow.RecallBoxToScreenCenterRequested += async (_, boxId) =>
                await GuardRefreshAsync(
                    async () =>
                    {
                        if (await (await desktopReady.Task).CenterBoxOnScreenAsync(boxId))
                        {
                            mainViewModel.ReportStatus(Strings.Get("MovedTheBoxToTheCenterOfTheMain"));
                        }
                    },
                    "CenterBoxOnScreenAsync",
                    logger);
            _mainWindow.DesktopShellRestarted += async (_, _) =>
                await GuardRefreshAsync(
                    async () => await (await desktopReady.Task).RecoverDesktopHostsAsync(),
                    "RecoverDesktopHostsAsync",
                    logger);
            MainWindow = _mainWindow;
            if (!silentStart)
            {
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (Volatile.Read(ref _shutdownStarted) != 0) return;
                _mainWindow.Show();
            }
            startupTimer.Mark(silentStart ? "主窗口已隐藏（静默启动）" : "主窗口已显示");
            uiStallMonitor.BeginInteractivePhase();
            StartSingleInstanceServer(logger);
            if (!silentStart)
            {
                // Show() 返回时首帧还在派发器队列里。让渲染先完成，再继续
                // 初始化托盘与桌面盒子；静默启动没有首帧，不需要这一轮调度。
                await System.Windows.Threading.Dispatcher.Yield(
                    System.Windows.Threading.DispatcherPriority.ContextIdle);
            }

            if (Volatile.Read(ref _shutdownStarted) != 0)
            {
                return;
            }

            InitializeTaskbarIcon(paths, logger);
            // 管理器的窗口监控与鼠标钩子安装发生在首帧之后。
            var desktopBoxManager = new DesktopBoxManager(
                drawerService,
                todoService,
                launcher,
                shellChangeNotifier,
                logger,
                boxVisualStyleStore,
                boxPositionLockStateStore,
                () => mainViewModel.Settings.IsDesktopDoubleClickEnabled) { Alignment = alignment, Layer = _pluginRuntime.Layer };
            _desktopBoxManager = desktopBoxManager;
            desktopBoxManager.ShowDesktopActivated += (_, _) =>
                _mainWindow.SendBehindDesktop();
            _contentSync = new BoxContentSyncCoordinator(changes,
                [mainViewModel, quickPanelViewModel, desktopBoxManager],
                action => Dispatcher.BeginInvoke(action), logger);
            mainViewModel.BoxesChanged += (_, change) =>
            {
                // Skip the initial MainViewModel snapshot, but deliver later changes
                // even while desktop windows are still being created.
                if (refreshCoordinator.IsMainViewModelLoaded || change.BoxId is not null)
                    _contentSync?.Request(change.RefreshRequest);
            };
            desktopBoxManager.DesktopBackgroundDoubleClicked += (_, _) =>
            {
                if (mainViewModel.Settings.ToggleDesktopIconsCommand.CanExecute(null))
                {
                    mainViewModel.Settings.ToggleDesktopIconsCommand.Execute(null);
                }
            };
            startupTimer.Mark("桌面盒子管理器就绪（首帧后）");

            var layoutBackupStates = await Task.WhenAll(
                Enumerable.Range(1, 3).Select(async slot =>
                    (Slot: slot, HasBackup: await desktopBoxManager.HasLayoutBackupAsync(slot, startupSettings))));
            if (Volatile.Read(ref _shutdownStarted) != 0)
            {
                return;
            }
            foreach (var state in layoutBackupStates)
            {
                _mainWindow.SetLayoutBackupSlotState(state.Slot, state.HasBackup);
            }
            startupTimer.Mark("布局备份状态就绪（启动快照）");
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (Volatile.Read(ref _shutdownStarted) != 0) return;

            await mainViewModel.LoadAsync(startupSettings);
            if (Volatile.Read(ref _shutdownStarted) != 0)
            {
                return;
            }
            refreshCoordinator.MarkMainViewModelLoaded();
            startupTimer.Mark("主窗口数据加载完成");
            // 快捷面板不再随启动预加载：首次打开时由 EnsureLoadedAsync 完整加载。
            // 桌面盒子首次刷新只有这一个入口，串行保护与运行期刷新事件保持不变。
            await desktopBoxManager.RefreshAsync(startupSettings);
            if (Volatile.Read(ref _shutdownStarted) != 0)
            {
                return;
            }
            if (refreshCoordinator.CompleteInitialRefresh())
            {
                await desktopBoxManager.RefreshAsync();
                if (Volatile.Read(ref _shutdownStarted) != 0)
                {
                    return;
                }
            }
            desktopReady.TrySetResult(desktopBoxManager);
            startupTimer.Mark("桌面盒子全部就绪");
            // The updater kills and rolls back a version that is not confirmed in time,
            // so confirm before any dialog that waits for the user.
            await updateService.ConfirmUpdateStartupAsync();
            if (isElevated)
            {
                mainViewModel.ReportStatus(Strings.Get("RunningAsAdministratorWindowsRestrictsFileDropsFromWindows"));
            }
            if (drawerService.RecoveryWarnings.Count > 0)
            {
                var details = string.Join(
                    Environment.NewLine,
                    drawerService.RecoveryWarnings.Take(3));
                logger.Error(new IOException(details), "File move recovery needs attention.");
                mainViewModel.ReportStatus(Strings.Get("SomeFileMovesNeedManualReviewOtherBoxesRemain"));
                DialogService.Shared.Notify(
                    Strings.Get("SomeFileMovesCouldNotBeRecoveredAutomaticallyAll")
                    + Environment.NewLine + details,
                    Strings.Get("WitchDrawerFileRecovery"));
            }
            if (Volatile.Read(ref _shutdownStarted) != 0) return;
            await FireAndForget.ObserveAsync(_pluginRuntime.EnsureInitializedAsync(), logger, "Plugin restore failed.");
            if (Volatile.Read(ref _shutdownStarted) != 0) return;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            startupTimer.Mark("启动完成");
        }
        catch (Exception exception)
        {
            desktopReady.TrySetException(exception);
            if (exception is SqliteCompatibilityException)
            {
                MessageBox.Show(exception.Message, "WitchDrawer", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else
            {
                var sb = new StringBuilder();
                for (var ex = exception; ex != null; ex = ex.InnerException)
                {
                    sb.AppendLine(ex.GetType().Name + ": " + ex.Message);
                    sb.AppendLine(ex.StackTrace);
                    sb.AppendLine("---");
                }
                MessageBox.Show(sb.ToString(), "WitchDrawer startup failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            if (_logger is FileAppLogger fileLogger)
            {
                fileLogger.Error(exception, "Application startup failed.");
                await fileLogger.DisposeAsync();
            }
            Shutdown(-1);
        }
    }

    internal static async Task<(StartupSettingsSnapshot Settings, QuickPanelHotKey HotKey)>
        InitializeDataAndLoadStartupStateAsync(
            DrawerService drawerService,
            QuickPanelHotKeySettingsStore quickPanelHotKeySettings,
            CancellationToken cancellationToken = default)
    {
        await drawerService.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var settings = new StartupSettingsSnapshot(
            await drawerService.GetAllSettingsAsync(cancellationToken).ConfigureAwait(false));
        var hotKey = await quickPanelHotKeySettings.LoadAsync(cancellationToken, settings).ConfigureAwait(false);
        return (settings, hotKey);
    }

    private static AppTheme LoadSavedTheme(StartupSettingsSnapshot settings)
    {
        var savedTheme = settings.Get(ThemeSettingKey);
        return Enum.TryParse<AppTheme>(savedTheme, ignoreCase: true, out var theme)
            ? theme
            : AppTheme.Moe;
    }

    private async Task GuardRefreshAsync(Func<Task> refresh, string operationName, IAppLogger logger)
    {
        if (Volatile.Read(ref _shutdownStarted) != 0)
        {
            return;
        }

        try
        {
            await refresh();
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _shutdownStarted) != 0)
        {
            // Pending startup actions are canceled when the user exits.
        }
        catch (Exception exception)
        {
            logger.Error(exception, $"Desktop box refresh failed during {operationName}.");
        }
    }

    private void StartSingleInstanceServer(IAppLogger logger)
    {
        _singleInstancePipeCts = new CancellationTokenSource();
        var cancellationToken = _singleInstancePipeCts.Token;

        _ = Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        SingleInstancePipeName,
                        PipeDirection.In,
                        maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(cancellationToken);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var command = await reader.ReadLineAsync(cancellationToken);
                    if (string.Equals(command, ActivateInstanceCommand, StringComparison.OrdinalIgnoreCase))
                    {
                        await Dispatcher.InvokeAsync(ActivateExistingMainWindow);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    logger.Error(exception, "Single-instance pipe server failed.");
                    await Task.Delay(250, cancellationToken);
                }
            }
        }, cancellationToken);
    }

    private static async Task SignalExistingInstanceAsync()
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                await using var client = new NamedPipeClientStream(
                    ".",
                    SingleInstancePipeName,
                    PipeDirection.Out,
                    PipeOptions.Asynchronous);

                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
                await client.ConnectAsync(timeoutCts.Token);
                await using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
                await writer.WriteLineAsync(ActivateInstanceCommand);
                return;
            }
            catch
            {
                await Task.Delay(120);
            }
        }
    }

    private void ActivateExistingMainWindow()
    {
        _mainWindow?.RestoreFromTray();
    }

    private void InitializeTaskbarIcon(AppPaths paths, IAppLogger logger)
    {
        var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");

        if (!File.Exists(iconPath))
        {
            iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico");
        }

        if (!File.Exists(iconPath))
        {
            iconPath = ExtractEmbeddedIcon();
        }

        _taskbarIcon = new TaskbarIcon(nint.Zero, iconPath, "WitchDrawer");

        _taskbarIcon.LeftClick += (_, _) =>
        {
            if (_mainWindow is null)
            {
                return;
            }

            if (_mainWindow.IsVisible)
            {
                _mainWindow.MinimizeToTray();
            }
            else
            {
                _mainWindow.RestoreFromTray();
            }
        };

        _taskbarIcon.RightClick += (_, _) =>
        {
            if (_mainWindow is null)
            {
                return;
            }

            var menu = CreatePopupMenu();
            var showOrHideText = _mainWindow.IsVisible ? Strings.Get("HideMainWindow") : Strings.Get("ShowMainWindow");
            AppendMenuW(menu, 0, 1, showOrHideText);
            AppendMenuW(menu, 0, 2, Strings.Get("ShowAllBoxes"));
            AppendMenuW(menu, 0, 3, Strings.Get("QuitWitchDrawer"));

            var pt = GetCursorPosition();
            _taskbarIcon.ShowContextMenu(menu, pt.X, pt.Y);
            DestroyMenu(menu);
        };

        _taskbarIcon.MenuCommand += async (_, e) =>
        {
            switch (e.CommandId)
            {
                case 1:
                    if (_mainWindow is null)
                    {
                        return;
                    }

                    if (_mainWindow.IsVisible)
                    {
                        _mainWindow.MinimizeToTray();
                    }
                    else
                    {
                        _mainWindow.RestoreFromTray();
                    }
                    break;
                case 2:
                    if (_desktopBoxManager is not null)
                    {
                        await GuardRefreshAsync(
                            () => _desktopBoxManager.ShowAllAsync(),
                            "ShowAllAsync",
                            logger);
                    }
                    break;
                case 3:
                    await PerformShutdownAsync();
                    break;
            }
        };

        _taskbarIcon.Show();
    }

    private bool ConfirmSilentMove(IReadOnlyList<FileMoveRequest> moves)
        => Dispatcher.Invoke(() => Volatile.Read(ref _shutdownStarted) == 0
            && DialogService.Shared.ConfirmMove(moves));

    private static Task<bool> ConfirmUpdateAsync(UpdateCheckResult result)
    {
        var versionText = $"v{result.LatestVersion.Major}.{result.LatestVersion.Minor}.{result.LatestVersion.Build}";
        var choice = DialogService.Shared.ConfirmWithDetails(
            Strings.Format("VersionIsAvailableNNUpdateNowNTheUpdateWill", versionText),
            Strings.Get("UpdateAvailable"),
            Strings.Get("WhatsNew"),
            result.ReleaseNotes);
        return Task.FromResult(choice);
    }

    private async Task PerformShutdownAsync()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
        {
            return;
        }

        _desktopReady?.TrySetCanceled();
        _taskbarIcon?.Dispose();
        _taskbarIcon = null;

        _contentSync?.Dispose();
        _contentSync = null;
        _mainWindow?.ViewModel.Plugins?.Dispose();
        if (_pluginRuntime is not null)
        {
            try { await _pluginRuntime.ShutdownAsync(); }
            catch (Exception exception) { _logger?.Error(exception, "Plugin shutdown failed."); }
        }
        _pluginService?.Dispose();
        var desktopBoxManager = _desktopBoxManager;
        _desktopBoxManager = null;
        if (desktopBoxManager is not null)
        {
            try
            {
                // Keep the dispatcher free while positions are saved and desktop windows close.
                // A synchronous wait here deadlocks because CloseAllAsync resumes on the UI thread.
                await desktopBoxManager.CloseAllAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException exception)
            {
                _logger?.Error(exception, "Timed out while closing desktop boxes during shutdown.");
            }
            catch (Exception exception)
            {
                // Shutdown must remain available even if position persistence or native cleanup fails.
                _logger?.Error(exception, "Failed to close desktop boxes during shutdown.");
            }
        }

        if (_mainWindow is not null)
        {
            try
            {
                await _mainWindow.ViewModel.Settings.FlushPendingThemeSettingsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception exception)
            {
                _logger?.Error(exception, "Failed to flush theme settings during shutdown.");
            }
            _mainWindow.ForceClose();
            _mainWindow = null;
        }

        if (_logger is FileAppLogger fileLogger) await fileLogger.DisposeAsync();
        Shutdown(0);
    }

    /// <summary>
    /// 数据目录迁移后的重启：先布置一个分离的"等待当前进程退出再启动"的辅助进程，
    /// 再走完整关闭流程。直接启动新进程会被单实例检测吸收（新实例信号旧实例后自行退出），
    /// 导致重启落空；绕过 PerformShutdownAsync 又可能丢掉位置保存等收尾工作。
    /// </summary>
    internal async Task RestartApplicationAsync()
    {
        try
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath))
            {
                using var currentProcess = System.Diagnostics.Process.GetCurrentProcess();
                System.Diagnostics.Process.Start(ApplicationRestart.CreateStartInfo(
                    processPath, AppContext.BaseDirectory, currentProcess.Id,
                    currentProcess.StartTime.ToUniversalTime().Ticks));
            }
        }
        catch (Exception exception)
        {
            // 重启安排失败不阻塞关闭：用户可手动启动。
            _logger?.Error(exception, "Failed to schedule application restart after migration.");
        }

        await PerformShutdownAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pluginService?.Dispose();
        // Early startup failures can exit without running the normal asynchronous shutdown.
        if (_logger is FileAppLogger fileLogger) _ = fileLogger.DisposeAsync();
        _singleInstancePipeCts?.Cancel();
        _singleInstancePipeCts?.Dispose();
        _taskbarIcon?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static NativePoint GetCursorPosition()
    {
        GetCursorPos(out var pt);
        return pt;
    }

    private static string ExtractEmbeddedIcon()
    {
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WitchDrawer");
        Directory.CreateDirectory(tempDir);
        var tempPath = System.IO.Path.Combine(tempDir, "app.ico");

        if (File.Exists(tempPath))
        {
            return tempPath;
        }

        var uri = new Uri("pack://application:,,,/Assets/app.ico");
        var resourceInfo = Application.GetResourceStream(uri);

        if (resourceInfo is not null)
        {
            using var stream = resourceInfo.Stream;
            using var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write);
            stream.CopyTo(fs);
        }

        return tempPath;
    }
}
