using System.IO;
using Microsoft.Data.Sqlite;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Core;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;
using WitchDrawer.Native.Files;

namespace WitchDrawer.App.Tests;

public sealed class BoxFreeResizeTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WitchDrawerTests", Guid.NewGuid().ToString("N"));
    private readonly DrawerRepository _repository;
    private readonly DrawerService _service;
    private readonly RecordingLogger _logger = new();

    public BoxFreeResizeTests()
    {
        var paths = new AppPaths(_root);
        _repository = new DrawerRepository(paths.DatabasePath);
        _service = new DrawerService(paths, _repository);
    }

    public Task InitializeAsync() => _service.InitializeAsync();

    public async Task DisposeAsync()
    {
        for (var attempt = 0; Directory.Exists(_root); attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 9)
            {
                await Task.Delay(100);
            }
        }
    }

    private DesktopBoxViewModel Desktop(Box box) =>
        new(box, _service, new TodoService(_repository), new NoOpFileLauncher(),
            new ShellChangeNotifierService(), _logger, BoxVisualStyle.Modern);

    [Theory]
    [InlineData(BoxType.Normal)]
    [InlineData(BoxType.Pixel)]
    [InlineData(BoxType.Mapping)]
    public async Task GridDrag_SnapsAndPersists_UpdatesSelectedSettings(BoxType type)
    {
        var box = await _service.CreateBoxAsync("grid", type);
        var vm = Desktop(box);
        var settings = new BoxSizeSettingsViewModel(_service, _logger);
        settings.SetTargetBox(new BoxViewModel(box, _service, BoxVisualStyle.Modern, false));
        await settings.WaitForPendingLoadsAsync();

        Assert.True(settings.HasSelection);
        Assert.True(vm.ShowFixedResizeHandle);
        var original = vm.SizeMode;
        vm.ResizeFixedGrid(6.8 * vm.LayoutSettings.ItemSlotWidth, 3.2 * vm.LayoutSettings.ItemSlotHeight);
        Assert.Equal(new BoxSizeModeState(true, 7, 3), vm.SizeMode);
        Assert.Equal(21, vm.FixedCapacity);
        Assert.True(settings.IsAdaptiveMode);
        Assert.Null(await _service.GetSettingAsync(BoxViewModel.GetSizeModeSettingKey(box.Id)));

        await vm.CompleteGridResizeAsync(original, canceled: false);
        Assert.True(settings.IsFixedMode);
        Assert.Equal((7, 3), (settings.FixedColumns, settings.FixedRows));
        var restored = Desktop(box);
        await restored.LoadSizeModeAsync(new StartupSettingsSnapshot(await _service.GetAllSettingsAsync()));
        Assert.Equal(vm.SizeMode, restored.SizeMode);

        await settings.UseAdaptiveModeCommand.ExecuteAsync(null);
        await restored.LoadSizeModeAsync();
        Assert.Equal(BoxSizeModeState.Adaptive, restored.SizeMode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GridCancel_RestoresOriginalModeWithoutSaving(bool startFixed)
    {
        var box = await _service.CreateBoxAsync("cancel", BoxType.Normal);
        var vm = Desktop(box);
        var original = startFixed ? new BoxSizeModeState(true, 4, 2) : BoxSizeModeState.Adaptive;
        vm.ApplySizeMode(original);
        vm.ResizeFixedGrid(500, 450);
        Assert.NotEqual(original, vm.SizeMode);

        await vm.CompleteGridResizeAsync(original, canceled: true);
        Assert.Equal(original, vm.SizeMode);
        Assert.Equal(!startFixed, double.IsNaN(vm.GridViewportWidth));
        Assert.Null(await _service.GetSettingAsync(BoxViewModel.GetSizeModeSettingKey(box.Id)));
    }

    [Fact]
    public async Task GridDrag_PreservesOccupiedExtentAndDoesNotRebuildPositions()
    {
        var box = await _service.CreateBoxAsync("occupied", BoxType.Mapping);
        var path = Path.Combine(_root, "sample.txt");
        await File.WriteAllTextAsync(path, "sample");
        var item = await _service.ImportPathAsync(box.Id, path);
        await _service.UpdateItemGridPositionAsync(item.Id, 4, 2);
        var vm = Desktop(box);
        await vm.LoadAsync();
        var version = vm.GridLayoutVersion;

        vm.ResizeFixedGrid(-10, 0);
        Assert.Equal(new BoxSizeModeState(true, 5, 3), vm.SizeMode);
        Assert.Equal(version, vm.GridLayoutVersion);
        Assert.Equal(5 * vm.LayoutSettings.ItemSlotWidth, vm.GridCanvasWidth);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task FullMappingList_RejectsCrossBoxDropAndKeepsSourceReference()
    {
        var source = await _service.CreateBoxAsync("source", BoxType.Mapping);
        var target = await _service.CreateBoxAsync("target", BoxType.Mapping);
        var path = Path.Combine(_root, "source.txt");
        var existing = Path.Combine(_root, "existing.txt");
        await File.WriteAllTextAsync(path, "preserved");
        await File.WriteAllTextAsync(existing, "existing");
        var item = await _service.ImportPathAsync(source.Id, path);
        var vm = Desktop(target);
        vm.ApplySizeMode(new BoxSizeModeState(true, 1, 1));
        await vm.UseMappingListModeCommand.ExecuteAsync(null);
        // 另一入口已占用最后一格，窗口集合尚未刷新。
        var current = await _service.ImportPathAsync(target.Id, existing);

        Assert.False(await vm.DropDrawerItemAsync(item.Id, 0, 0, source.Id));
        Assert.Equal(item, Assert.Single(await _service.GetItemsAsync(source.Id)));
        Assert.Equal(current, Assert.Single(await _service.GetItemsAsync(target.Id)));
        Assert.Equal("preserved", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task MappingModes_SwitchHandlesAndRetainIndependentSizes()
    {
        var box = await _service.CreateBoxAsync("mapping", BoxType.Mapping);
        var vm = Desktop(box);
        vm.ApplySizeMode(new BoxSizeModeState(true, 5, 4));
        await vm.UseMappingListModeCommand.ExecuteAsync(null);
        Assert.False(vm.ShowFixedResizeHandle);
        Assert.True(vm.ShowListHeightResizeHandle);
        vm.ResizeFixedGrid(10, 10);
        vm.ResizeMappingListHeight(6 * vm.LayoutSettings.MappingListRowHeight);
        vm.ApplyRollUpState(true);
        Assert.False(vm.ShowListHeightResizeHandle);
        vm.ApplyRollUpState(false);
        await vm.UseMappingGridModeCommand.ExecuteAsync(null);
        Assert.True(vm.ShowFixedResizeHandle);
        Assert.False(vm.ShowListHeightResizeHandle);
        Assert.Equal(new BoxSizeModeState(true, 5, 4), vm.SizeMode);
        Assert.Equal(6 * vm.LayoutSettings.MappingListRowHeight, vm.MappingListHeight);
        vm.ApplyRollUpState(true);
        Assert.False(vm.ShowFixedResizeHandle);
    }

    [Fact]
    public async Task ListHeight_AutoByDefault_SnapsPersistsAndCanReset()
    {
        var box = await _service.CreateBoxAsync("list", BoxType.Mapping);
        var vm = Desktop(box);
        var key = DesktopBoxViewModel.GetMappingListHeightSettingKey(box.Id);
        await vm.LoadMappingListHeightAsync(StartupSettingsSnapshot.Empty);
        Assert.True(double.IsNaN(vm.MappingListHeight));

        var row = vm.LayoutSettings.MappingListRowHeight;
        vm.ResizeMappingListHeight(6.3 * row);
        Assert.Equal(6 * row, vm.MappingListHeight);
        await vm.CompleteListHeightResizeAsync(double.NaN, canceled: false);
        var snapshot = new StartupSettingsSnapshot(await _service.GetAllSettingsAsync());
        var restored = Desktop(box);
        await restored.LoadMappingListHeightAsync(snapshot);
        Assert.Equal(6 * row, restored.MappingListHeight);
        var original = restored.MappingListHeight;
        restored.ResizeMappingListHeight(double.NaN);
        await restored.CompleteListHeightResizeAsync(original, canceled: false);
        Assert.Null(await _service.GetSettingAsync(key));
        await vm.LoadMappingListHeightAsync();
        Assert.True(double.IsNaN(vm.MappingListHeight));
    }

    [Fact]
    public async Task ListHeight_ClampsAndCancelRestoresAuto()
    {
        var box = await _service.CreateBoxAsync("list", BoxType.Mapping);
        var vm = Desktop(box);
        vm.ResizeMappingListHeight(-1);
        Assert.Equal(vm.LayoutSettings.MappingListMinHeight, vm.MappingListHeight);
        vm.ResizeMappingListHeight(10000);
        Assert.Equal(vm.LayoutSettings.MappingListMaxHeight, vm.MappingListHeight);
        await vm.CompleteListHeightResizeAsync(double.NaN, canceled: true);
        Assert.True(double.IsNaN(vm.MappingListHeight));
        Assert.Null(await _service.GetSettingAsync(DesktopBoxViewModel.GetMappingListHeightSettingKey(box.Id)));

        vm.ResizeMappingListHeight(10000);
        await vm.CompleteListHeightResizeAsync(double.NaN, canceled: false);
        var restored = Desktop(box);
        await restored.LoadMappingListHeightAsync();
        Assert.Equal(vm.LayoutSettings.MappingListMaxHeight, restored.MappingListHeight);
    }

    [Fact]
    public async Task SaveFailure_RollsBackGridAndListAndReportsErrors()
    {
        var box = await _service.CreateBoxAsync("rollback", BoxType.Mapping);
        var vm = Desktop(box);
        var path = new AppPaths(_root).DatabasePath;
        await using (var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER RejectResize BEFORE INSERT ON AppSettings
                BEGIN SELECT RAISE(ABORT, 'fixture'); END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        vm.ResizeFixedGrid(400, 240);
        await vm.CompleteGridResizeAsync(BoxSizeModeState.Adaptive, canceled: false);
        Assert.Equal(BoxSizeModeState.Adaptive, vm.SizeMode);
        vm.ResizeMappingListHeight(160);
        await vm.CompleteListHeightResizeAsync(double.NaN, canceled: false);
        Assert.True(double.IsNaN(vm.MappingListHeight));
        Assert.Equal(2, _logger.Errors.Count);
        Assert.All(_logger.Errors, error => Assert.IsType<SqliteException>(error));
    }

    [Theory]
    [InlineData(BoxType.Drawer)]
    [InlineData(BoxType.Todo)]
    public async Task NonGridBoxes_KeepTheirOwnResizeControls(BoxType type)
    {
        var vm = Desktop(await _service.CreateBoxAsync("separate", type));
        vm.ResizeFixedGrid(320, 240);
        Assert.False(vm.IsFixedSize);
        Assert.False(vm.ShowFixedResizeHandle);
        Assert.False(vm.ShowListHeightResizeHandle);
    }

    private sealed class NoOpFileLauncher : IFileLauncher
    {
        public Task OpenAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingLogger : IAppLogger
    {
        public List<Exception> Errors { get; } = [];
        public void Info(string message) { }
        public void Error(Exception exception, string message) => Errors.Add(exception);
    }
}
