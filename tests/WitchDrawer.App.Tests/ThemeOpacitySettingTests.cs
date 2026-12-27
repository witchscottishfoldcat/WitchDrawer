using System.Globalization;
using System.IO;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Core;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.App.Tests;

[Collection("AppThemeManager")]
public sealed class ThemeOpacitySettingTests
{
    [Fact]
    public async Task UpgradeWithoutAppearanceSettings_PreservesCustomOpacityWithoutRounding()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        AppThemeManager.ResetBoxOpacitiesForTests();
        await workspace.DrawerService.SetSettingAsync(SettingsViewModel.ThemeBoxOpacityMigrationVersionSettingKey, "2");
        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            await workspace.DrawerService.SetSettingAsync(SettingsViewModel.GetThemeBoxOpacitySettingKey(theme), "0.68765");
        }

        try
        {
            await workspace.ViewModel.LoadAsync();
            foreach (var theme in Enum.GetValues<AppTheme>())
            {
                Assert.Equal(0.68765, AppThemeManager.GetBoxOpacity(theme), 5);
                Assert.Equal(AppThemeManager.GetDesktopBoxColor(theme, "GlassStrokeBrush", 0.68765),
                    AppThemeManager.GetDesktopBoxBorderColor(theme));
                Assert.Equal(AppThemeManager.GetDesktopBoxColor(theme, "GlassInnerBrush", 0.68765),
                    AppThemeManager.GetDesktopIconFrameColor(theme));
                Assert.Null(await workspace.DrawerService.GetSettingAsync(SettingsViewModel.BoxBorderOpacitySettingKeyPrefix + theme));
                Assert.Null(await workspace.DrawerService.GetSettingAsync(SettingsViewModel.IconFrameOpacitySettingKeyPrefix + theme));
            }
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    [Fact]
    public async Task Load_RestoresIndependentAppearanceSettingsForEveryTheme()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        AppThemeManager.ResetBoxOpacitiesForTests();
        var values = new[] { (AppTheme.Moe, "0.70", "0.35"), (AppTheme.Glass, "0", "1"), (AppTheme.Crystal, "0.55", "0.15") };
        foreach (var (theme, border, frame) in values)
        {
            await workspace.DrawerService.SetSettingAsync(SettingsViewModel.BoxBorderOpacitySettingKeyPrefix + theme, border);
            await workspace.DrawerService.SetSettingAsync(SettingsViewModel.IconFrameOpacitySettingKeyPrefix + theme, frame);
        }

        try
        {
            await workspace.ViewModel.LoadAsync();
            foreach (var (theme, border, frame) in values)
            {
                Assert.Equal(double.Parse(border, CultureInfo.InvariantCulture), AppThemeManager.GetBoxBorderOpacity(theme));
                Assert.Equal(double.Parse(frame, CultureInfo.InvariantCulture), AppThemeManager.GetIconFrameOpacity(theme));
            }
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-0.5")]
    [InlineData("2")]
    [InlineData("invalid")]
    public async Task InvalidAppearanceSettings_RetainOriginalAppearance(string value)
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        AppThemeManager.ResetBoxOpacitiesForTests();
        var theme = workspace.ViewModel.Settings.CurrentTheme;
        await workspace.DrawerService.SetSettingAsync(SettingsViewModel.BoxBorderOpacitySettingKeyPrefix + theme, value);
        await workspace.DrawerService.SetSettingAsync(SettingsViewModel.IconFrameOpacitySettingKeyPrefix + theme, value);
        try
        {
            await workspace.ViewModel.LoadAsync();
            Assert.Equal(AppThemeManager.GetDesktopBoxColor(theme, "GlassStrokeBrush", AppThemeManager.GetBoxOpacity(theme)),
                AppThemeManager.GetDesktopBoxBorderColor(theme));
            Assert.Equal(AppThemeManager.GetDesktopBoxColor(theme, "GlassInnerBrush", AppThemeManager.GetBoxOpacity(theme)),
                AppThemeManager.GetDesktopIconFrameColor(theme));
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    [Fact]
    public async Task RapidChanges_SaveBothControlsAndReloadWithoutTouchingOtherThemes()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        AppThemeManager.ResetBoxOpacitiesForTests();
        try
        {
            await workspace.ViewModel.LoadAsync();
            var theme = workspace.ViewModel.Settings.CurrentTheme;
            var opacity = AppThemeManager.GetBoxOpacity(theme);
            for (var percent = 10; percent <= 75; percent++)
            {
                workspace.ViewModel.Settings.BoxBorderTransparencyPercent = percent;
                workspace.ViewModel.Settings.IconFrameTransparencyPercent = percent - 10;
            }

            workspace.ViewModel.Settings.BoxBorderTransparencyPercent = double.NaN;
            workspace.ViewModel.Settings.IconFrameTransparencyPercent = double.PositiveInfinity;
            await WaitForSettingAsync(workspace, SettingsViewModel.BoxBorderOpacitySettingKeyPrefix + theme, "0.25");
            await WaitForSettingAsync(workspace, SettingsViewModel.IconFrameOpacitySettingKeyPrefix + theme, "0.35");
            AppThemeManager.ResetBoxOpacitiesForTests();
            await workspace.ViewModel.LoadAsync();
            Assert.Equal(75, workspace.ViewModel.Settings.BoxBorderTransparencyPercent);
            Assert.Equal(65, workspace.ViewModel.Settings.IconFrameTransparencyPercent);
            Assert.Equal(opacity, AppThemeManager.GetBoxOpacity(theme));
            foreach (var other in Enum.GetValues<AppTheme>().Where(value => value != theme))
            {
                Assert.Null(await workspace.DrawerService.GetSettingAsync(SettingsViewModel.BoxBorderOpacitySettingKeyPrefix + other));
                Assert.Null(await workspace.DrawerService.GetSettingAsync(SettingsViewModel.IconFrameOpacitySettingKeyPrefix + other));
            }
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    [Fact]
    public async Task ResetDuringPendingSave_RestoresOnlyCurrentThemeAndKeepsEditorChoice()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        AppThemeManager.ResetBoxOpacitiesForTests();
        var theme = workspace.ViewModel.Settings.CurrentTheme;
        var other = Enum.GetValues<AppTheme>().First(value => value != theme);
        await workspace.DrawerService.SetSettingAsync(SettingsViewModel.BoxBorderOpacitySettingKeyPrefix + theme, "0.15");
        await workspace.DrawerService.SetSettingAsync(SettingsViewModel.IconFrameOpacitySettingKeyPrefix + theme, "0.25");
        await workspace.DrawerService.SetSettingAsync(SettingsViewModel.BoxBorderOpacitySettingKeyPrefix + other, "0.55");
        await workspace.DrawerService.SetSettingAsync(SettingsViewModel.EditorFollowsBoxOpacitySettingKey, bool.TrueString);
        try
        {
            await workspace.ViewModel.LoadAsync();
            workspace.ViewModel.Settings.ThemeTransparencyPercent = 42;
            workspace.ViewModel.Settings.BoxBorderTransparencyPercent = 95;
            workspace.ViewModel.Settings.IconFrameTransparencyPercent = 65;
            workspace.ViewModel.Settings.ResetThemeTransparencyCommand.Execute(null);
            await WaitForSettingAsync(workspace, SettingsViewModel.BoxBorderOpacitySettingKeyPrefix + theme, null);
            await WaitForSettingAsync(workspace, SettingsViewModel.IconFrameOpacitySettingKeyPrefix + theme, null);
            await WaitForSettingAsync(workspace, SettingsViewModel.GetThemeBoxOpacitySettingKey(theme),
                FormatOpacity(AppThemeManager.GetDefaultBoxOpacity(theme)));
            AppThemeManager.ResetBoxOpacitiesForTests();
            await workspace.ViewModel.LoadAsync();
            Assert.Equal(AppThemeManager.GetDefaultBoxOpacity(theme), AppThemeManager.GetBoxOpacity(theme));
            Assert.Equal(AppThemeManager.GetDesktopBoxColor(theme, "GlassStrokeBrush", AppThemeManager.GetBoxOpacity(theme)),
                AppThemeManager.GetDesktopBoxBorderColor(theme));
            Assert.Equal(AppThemeManager.GetDesktopBoxColor(theme, "GlassInnerBrush", AppThemeManager.GetBoxOpacity(theme)),
                AppThemeManager.GetDesktopIconFrameColor(theme));
            Assert.Equal(0.55, AppThemeManager.GetBoxBorderOpacity(other));
            Assert.True(workspace.ViewModel.Settings.EditorFollowsBoxOpacity);
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    private static async Task WaitForSettingAsync(ThemeWorkspace workspace, string key, string? expected)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (await workspace.DrawerService.GetSettingAsync(key) == expected)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Equal(expected, await workspace.DrawerService.GetSettingAsync(key));
    }

    [Fact]
    public async Task FirstLaunch_UsesThemeSpecificDefaultOpacities()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        AppThemeManager.ResetBoxOpacitiesForTests(AppThemeManager.MaximumBoxOpacity);

        try
        {
            await workspace.ViewModel.LoadAsync();

            foreach (var theme in Enum.GetValues<AppTheme>())
            {
                Assert.Equal(
                    AppThemeManager.GetDefaultBoxOpacity(theme),
                    AppThemeManager.GetBoxOpacity(theme),
                    3);
                Assert.Equal(
                    FormatOpacity(AppThemeManager.GetDefaultBoxOpacity(theme)),
                    await workspace.DrawerService.GetSettingAsync(
                        SettingsViewModel.GetThemeBoxOpacitySettingKey(theme)));
            }

            Assert.Equal(0, workspace.ViewModel.Settings.ThemeTransparencyPercent);
            Assert.Equal("0%", workspace.ViewModel.Settings.ThemeTransparencyLabel);
            Assert.Equal(
                "2",
                await workspace.DrawerService.GetSettingAsync(
                    SettingsViewModel.ThemeBoxOpacityMigrationVersionSettingKey));
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    [Fact]
    public async Task Upgrade_PreservesOldThemeOpacityAndMigratesTransparentCrystalFlag()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        await workspace.DrawerService.SetSettingAsync(
            MainViewModel.AboutPageShownSettingKey,
            bool.TrueString);
        await workspace.DrawerService.SetSettingAsync("Theme", AppTheme.Glass.ToString());
        await workspace.DrawerService.SetSettingAsync("CrystalBoxTransparency", bool.TrueString);
        AppThemeManager.ResetBoxOpacitiesForTests();

        try
        {
            await workspace.ViewModel.LoadAsync();

            Assert.Equal(
                AppThemeManager.GetLegacyBoxOpacity(AppTheme.Moe),
                AppThemeManager.GetBoxOpacity(AppTheme.Moe),
                3);
            Assert.Equal(
                AppThemeManager.GetLegacyBoxOpacity(AppTheme.Glass),
                AppThemeManager.GetBoxOpacity(AppTheme.Glass),
                3);
            Assert.Equal(
                AppThemeManager.DefaultBoxOpacity,
                AppThemeManager.GetBoxOpacity(AppTheme.Crystal),
                3);
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    [Fact]
    public async Task InstallWithoutOldThemeSettings_UsesThemeSpecificDefaults()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        AppThemeManager.ResetBoxOpacitiesForTests();

        try
        {
            await workspace.ViewModel.LoadAsync();

            foreach (var theme in Enum.GetValues<AppTheme>())
            {
                Assert.Equal(
                    AppThemeManager.GetDefaultBoxOpacity(theme),
                    AppThemeManager.GetBoxOpacity(theme),
                    3);
            }
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    [Fact]
    public async Task Load_RestoresIndependentSavedOpacityForEveryTheme()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        await workspace.DrawerService.SetSettingAsync(
            SettingsViewModel.ThemeBoxOpacityMigrationVersionSettingKey,
            "2");
        await workspace.DrawerService.SetSettingAsync(
            SettingsViewModel.GetThemeBoxOpacitySettingKey(AppTheme.Moe),
            "0.25");
        await workspace.DrawerService.SetSettingAsync(
            SettingsViewModel.GetThemeBoxOpacitySettingKey(AppTheme.Glass),
            "0.55");
        await workspace.DrawerService.SetSettingAsync(
            SettingsViewModel.GetThemeBoxOpacitySettingKey(AppTheme.Crystal),
            "0.85");
        AppThemeManager.ResetBoxOpacitiesForTests();

        try
        {
            await workspace.ViewModel.LoadAsync();

            Assert.Equal(0.25, AppThemeManager.GetBoxOpacity(AppTheme.Moe), 3);
            Assert.Equal(0.55, AppThemeManager.GetBoxOpacity(AppTheme.Glass), 3);
            Assert.Equal(0.85, AppThemeManager.GetBoxOpacity(AppTheme.Crystal), 3);
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    [Fact]
    public async Task UpgradeFromVersionOne_CorrectsGeneratedDefaultsAndKeepsCustomValues()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        await workspace.DrawerService.SetSettingAsync(
            SettingsViewModel.ThemeBoxOpacityMigrationVersionSettingKey,
            "1");
        await workspace.DrawerService.SetSettingAsync(
            SettingsViewModel.GetThemeBoxOpacitySettingKey(AppTheme.Moe),
            "0.25");
        await workspace.DrawerService.SetSettingAsync(
            SettingsViewModel.GetThemeBoxOpacitySettingKey(AppTheme.Glass),
            "1.00");
        await workspace.DrawerService.SetSettingAsync(
            SettingsViewModel.GetThemeBoxOpacitySettingKey(AppTheme.Crystal),
            "1.00");
        AppThemeManager.ResetBoxOpacitiesForTests();

        try
        {
            await workspace.ViewModel.LoadAsync();

            Assert.Equal(0.25, AppThemeManager.GetBoxOpacity(AppTheme.Moe), 3);
            Assert.Equal(0.82, AppThemeManager.GetBoxOpacity(AppTheme.Glass), 3);
            Assert.Equal(0.40, AppThemeManager.GetBoxOpacity(AppTheme.Crystal), 3);
            Assert.Equal(
                "2",
                await workspace.DrawerService.GetSettingAsync(
                    SettingsViewModel.ThemeBoxOpacityMigrationVersionSettingKey));
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    [Fact]
    public async Task ChangingSlider_AppliesAndPersistsCurrentThemeOpacity()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        AppThemeManager.ResetBoxOpacitiesForTests();

        try
        {
            await workspace.ViewModel.LoadAsync();

            workspace.ViewModel.Settings.ThemeTransparencyPercent = 35;

            var settingKey = SettingsViewModel.GetThemeBoxOpacitySettingKey(
                AppThemeManager.CurrentTheme);
            string? savedOpacity = null;
            for (var attempt = 0; attempt < 40 && savedOpacity != "0.65"; attempt++)
            {
                await Task.Delay(25);
                savedOpacity = await workspace.DrawerService.GetSettingAsync(settingKey);
            }

            Assert.Equal(0.65, AppThemeManager.GetBoxOpacity(AppThemeManager.CurrentTheme), 3);
            Assert.Equal("0.65", savedOpacity);
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    [Fact]
    public async Task EditorOpacityFollow_DefaultsOffAndTogglePersistsTheChoice()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();

        await workspace.ViewModel.LoadAsync();

        Assert.False(workspace.ViewModel.Settings.EditorFollowsBoxOpacity);

        await workspace.ViewModel.Settings.ToggleEditorOpacityFollowCommand.ExecuteAsync(null);

        Assert.True(workspace.ViewModel.Settings.EditorFollowsBoxOpacity);
        Assert.Equal(
            bool.TrueString,
            await workspace.DrawerService.GetSettingAsync(
                SettingsViewModel.EditorFollowsBoxOpacitySettingKey));
    }

    [Fact]
    public async Task EditorOpacityFollow_LoadsTheSavedChoice()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        await workspace.DrawerService.SetSettingAsync(
            SettingsViewModel.EditorFollowsBoxOpacitySettingKey,
            bool.TrueString);

        await workspace.ViewModel.LoadAsync();

        Assert.True(workspace.ViewModel.Settings.EditorFollowsBoxOpacity);
    }

    [Fact]
    public async Task TransparencyPercent_RejectsNonFiniteDirectInput()
    {
        await using var workspace = await ThemeWorkspace.CreateAsync();
        AppThemeManager.ResetBoxOpacitiesForTests();

        try
        {
            await workspace.ViewModel.LoadAsync();
            workspace.ViewModel.Settings.ThemeTransparencyPercent = 35;

            workspace.ViewModel.Settings.ThemeTransparencyPercent = double.NaN;
            workspace.ViewModel.Settings.ThemeTransparencyPercent = double.PositiveInfinity;

            Assert.Equal(35, workspace.ViewModel.Settings.ThemeTransparencyPercent);
        }
        finally
        {
            AppThemeManager.ResetBoxOpacitiesForTests();
        }
    }

    private static string FormatOpacity(double opacity)
    {
        return opacity.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private sealed class ThemeWorkspace : IAsyncDisposable
    {
        private ThemeWorkspace(
            string root,
            DrawerService drawerService,
            MainViewModel viewModel)
        {
            Root = root;
            DrawerService = drawerService;
            ViewModel = viewModel;
        }

        public string Root { get; }

        public DrawerService DrawerService { get; }

        public MainViewModel ViewModel { get; }

        public static async Task<ThemeWorkspace> CreateAsync()
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                "WitchDrawerTests",
                Guid.NewGuid().ToString("N"));
            var paths = new AppPaths(root);
            var repository = new DrawerRepository(paths.DatabasePath);
            var drawerService = new DrawerService(paths, repository);
            await drawerService.InitializeAsync();
            var logger = new RecordingLogger();
            var launcher = new NoOpFileLauncher();
            var visualStyleStore = new BoxVisualStyleStore(drawerService, logger);
            var viewModel = MainViewModelFactory.Create(
                drawerService,
                new TodoService(repository),
                launcher,
                new WitchDrawer.Native.Files.ShellChangeNotifierService(),
                logger,
                new QuickPanelViewModel(drawerService, launcher, logger, visualStyleStore),
                new UpdateService(logger),
                visualStyleStore,
                new BoxPositionLockStateStore(drawerService, logger),
                paths,
                new DataStorageMigrationService(
                    paths,
                    repository,
                    new StorageLocationStore(Path.Combine(root, "storage-location.json"))),
                new AutoHideSettingsStore(drawerService));

            return new ThemeWorkspace(root, drawerService, viewModel);
        }

        public async ValueTask DisposeAsync()
        {
            await ViewModel.WaitForPendingLoadsAsync();
            await ViewModel.Settings.FlushPendingThemeSettingsAsync();
            await TestDirectoryCleanup.DeleteAsync(Root);
        }
    }

    private sealed class NoOpFileLauncher : IFileLauncher
    {
        public Task OpenAsync(string path, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class RecordingLogger : IAppLogger
    {
        public void Info(string message)
        {
        }

        public void Error(Exception exception, string message)
        {
        }
    }
}
