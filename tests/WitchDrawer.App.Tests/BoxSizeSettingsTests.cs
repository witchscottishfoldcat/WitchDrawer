using System.IO;
using CommunityToolkit.Mvvm.Messaging;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.Messages;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Core;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.App.Tests;

public sealed class BoxSizeSettingsTests
{
    [Fact]
    public void SizeModeState_RoundTripsThroughSerialization()
    {
        var fixedState = new BoxSizeModeState(true, 3, 2);

        Assert.Equal("Fixed:3:2", fixedState.Serialize());
        Assert.Equal(fixedState, BoxSizeModeState.Parse(fixedState.Serialize()));
        Assert.Equal(BoxSizeModeState.Adaptive, BoxSizeModeState.Parse("Adaptive"));
        Assert.Equal(BoxSizeModeState.Adaptive, BoxSizeModeState.Parse(null));
        Assert.Equal(BoxSizeModeState.Adaptive, BoxSizeModeState.Parse("garbage"));
    }

    [Fact]
    public void SizeModeState_ClampsOutOfRangeValues()
    {
        var parsed = BoxSizeModeState.Parse("Fixed:1001:0");

        Assert.Equal(new BoxSizeModeState(true, BoxSizeModeState.MaxColumns, BoxSizeModeState.MinCells), parsed);
    }

    [Fact]
    public void SizeModeState_PreservesValuesBeyondLegacyViewportLimits()
    {
        Assert.Equal(
            new BoxSizeModeState(true, 13, 9),
            BoxSizeModeState.Parse("Fixed:13:9"));
    }

    [Fact]
    public void SizeModeState_FitsExtent_EnforcesLowerBound()
    {
        Assert.True(new BoxSizeModeState(true, 3, 2).FitsExtent(3, 2));
        Assert.False(new BoxSizeModeState(true, 2, 2).FitsExtent(3, 2));
        Assert.False(new BoxSizeModeState(true, 3, 1).FitsExtent(3, 2));
        Assert.True(BoxSizeModeState.Adaptive.FitsExtent(12, 8));
    }

    [Fact]
    public async Task SizeSettingsViewModel_CanGrowPastLegacyTwelveByEightViewport()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, _) = await CreateDrawerServiceAsync(root);
            var box = new Box(
                Guid.NewGuid(),
                "普通收纳盒",
                BoxType.Normal,
                Path.Combine(root, "box"),
                0,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
            await drawerService.SetSettingAsync(
                BoxViewModel.GetSizeModeSettingKey(box.Id),
                "Fixed:12:8");
            var viewModel = new BoxSizeSettingsViewModel(drawerService, new RecordingLogger());

            viewModel.SetTargetBox(
                new BoxViewModel(box, drawerService, BoxVisualStyle.Modern, false));
            await viewModel.WaitForPendingLoadsAsync().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(viewModel.CanIncreaseColumns);
            Assert.True(viewModel.CanIncreaseRows);

            await viewModel.IncreaseColumnsCommand.ExecuteAsync(null);
            await viewModel.IncreaseRowsCommand.ExecuteAsync(null);

            Assert.Equal(13, viewModel.FixedColumns);
            Assert.Equal(9, viewModel.FixedRows);
            Assert.Equal(
                "Fixed:13:9",
                await drawerService.GetSettingAsync(BoxViewModel.GetSizeModeSettingKey(box.Id)));
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task DesktopBoxViewModel_FixedSizeKeepsViewportAutoAndClampsSlots()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = new Box(
                Guid.NewGuid(),
                "普通收纳盒",
                BoxType.Normal,
                Path.Combine(root, "box"),
                0,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
            var viewModel = new DesktopBoxViewModel(
                box,
                drawerService,
                new TodoService(repository),
                new NoOpFileLauncher(),
                new WitchDrawer.Native.Files.ShellChangeNotifierService(),
                new RecordingLogger(),
                BoxVisualStyle.Modern);

            Assert.False(viewModel.IsFixedSize);
            Assert.True(double.IsNaN(viewModel.GridViewportWidth));
            Assert.True(double.IsNaN(viewModel.GridViewportHeight));

            viewModel.ApplySizeMode(new BoxSizeModeState(true, 13, 9));

            // 固定模式将视口与画布硬性固定为 m×n 网格的真实物理尺寸。
            Assert.True(viewModel.IsFixedSize);
            var slotWidth = viewModel.LayoutSettings.ItemSlotWidth;
            var slotHeight = viewModel.LayoutSettings.ItemSlotHeight;
            Assert.Equal((13 * slotWidth) + DesktopBoxLayoutSettings.GridViewportFixedChromeInset, viewModel.GridViewportWidth);
            Assert.Equal((9 * slotHeight) + DesktopBoxLayoutSettings.GridViewportFixedChromeInset, viewModel.GridViewportHeight);
            Assert.Equal(13 * slotWidth, viewModel.GridCanvasWidth);
            Assert.Equal(9 * slotHeight, viewModel.GridCanvasHeight);

            var clamped = viewModel.GetGridSlot(slotWidth * 10, slotHeight * 10);
            Assert.Equal((10, 8), clamped);

            viewModel.ApplySizeMode(BoxSizeModeState.Adaptive);

            Assert.False(viewModel.IsFixedSize);
            var unclamped = viewModel.GetGridSlot(slotWidth * 10, slotHeight * 10);
            Assert.Equal((10, 10), unclamped);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task DesktopBoxViewModel_FixedSizeIsIgnoredForNonGridBoxes()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = new Box(
                Guid.NewGuid(),
                "抽屉收纳盒",
                BoxType.Drawer,
                null,
                0,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
            var viewModel = new DesktopBoxViewModel(
                box,
                drawerService,
                new TodoService(repository),
                new NoOpFileLauncher(),
                new WitchDrawer.Native.Files.ShellChangeNotifierService(),
                new RecordingLogger(),
                BoxVisualStyle.Modern);

            Assert.False(viewModel.SupportsFixedSize);

            viewModel.ApplySizeMode(new BoxSizeModeState(true, 3, 2));

            Assert.False(viewModel.IsFixedSize);
            Assert.True(double.IsNaN(viewModel.GridViewportWidth));
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public void DrawerCoverResize_KeepsExistingIconTilesAndSkipsUnchangedPreview()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "WitchDrawerCoverResize", Guid.NewGuid().ToString("N")));
        var repository = new DrawerRepository(paths.DatabasePath);
        var now = DateTimeOffset.UtcNow;
        var box = new Box(Guid.NewGuid(), "抽屉", BoxType.Drawer, null, 0, now, now);
        var viewModel = new DesktopBoxViewModel(
            box,
            new DrawerService(paths, repository),
            new TodoService(repository),
            new NoOpFileLauncher(),
            new WitchDrawer.Native.Files.ShellChangeNotifierService(),
            new RecordingLogger(),
            BoxVisualStyle.Modern);
        for (var index = 0; index < 8; index++)
        {
            viewModel.Items.Add(new DrawerItemViewModel(new DrawerItem(
                Guid.NewGuid(), box.Id, $"item {index}", ItemKind.File,
                null, null, index, now, now, index, 0)));
        }

        var cellWidth = viewModel.LayoutSettings.DrawerCoverCellWidth;
        var cellHeight = viewModel.LayoutSettings.DrawerCoverCellHeight;
        var inset = DesktopBoxLayoutSettings.DrawerSurfaceInset * 2;
        viewModel.ResizeDrawerCover((2 * cellWidth) + inset, (2 * cellHeight) + inset);
        var firstTile = viewModel.DrawerCoverTiles[0];
        var expandTile = viewModel.DrawerCoverTiles[^1];
        firstTile.IsSelected = true;

        viewModel.ResizeDrawerCover((3 * cellWidth) + inset, (2 * cellHeight) + inset);

        Assert.Same(firstTile, viewModel.DrawerCoverTiles[0]);
        Assert.True(viewModel.DrawerCoverTiles[0].IsSelected);
        Assert.Same(expandTile, viewModel.DrawerCoverTiles[^1]);
        Assert.Equal(6, viewModel.DrawerCoverTiles.Count);
        Assert.Equal(viewModel.Items[5], viewModel.DrawerPreviewItems[0]);

        var collectionChanges = 0;
        viewModel.DrawerCoverTiles.CollectionChanged += (_, _) => collectionChanges++;
        viewModel.DrawerPreviewItems.CollectionChanged += (_, _) => collectionChanges++;
        viewModel.ResizeDrawerCover((2 * cellWidth) + inset, (3 * cellHeight) + inset);

        Assert.Equal(0, collectionChanges);
        Assert.Same(firstTile, viewModel.DrawerCoverTiles[0]);
        Assert.Same(expandTile, viewModel.DrawerCoverTiles[^1]);

        var committedWidth = viewModel.DrawerCoverWidth;
        var committedGridWidth = viewModel.DrawerCoverGridWidth;
        viewModel.BeginDrawerCoverResize();
        viewModel.PreviewDrawerCoverResize((3 * cellWidth) + inset, (3 * cellHeight) + inset);
        Assert.True(viewModel.DrawerCoverDisplayWidth > committedWidth);
        Assert.Equal(committedWidth, viewModel.DrawerCoverWidth);
        Assert.Equal(committedGridWidth, viewModel.DrawerCoverGridWidth);
        Assert.Equal(3, viewModel.DrawerCoverDisplayColumns);
        Assert.Equal(3, viewModel.DrawerCoverDisplayRows);
        Assert.Equal(3 * cellWidth, viewModel.DrawerCoverDisplayGridWidth);
        Assert.Equal(8, viewModel.DrawerCoverTiles.Count);
        Assert.Same(firstTile, viewModel.DrawerCoverTiles[0]);
        Assert.True(collectionChanges > 0);
        viewModel.EndDrawerCoverResize(commit: false);
        Assert.Equal(committedWidth, viewModel.DrawerCoverDisplayWidth);
        Assert.Equal(2, viewModel.DrawerCoverDisplayColumns);
        Assert.Equal(6, viewModel.DrawerCoverTiles.Count);
        Assert.Same(expandTile, viewModel.DrawerCoverTiles[^1]);

        viewModel.BeginDrawerCoverResize();
        viewModel.PreviewDrawerCoverResize((3 * cellWidth) + inset, (3 * cellHeight) + inset);
        viewModel.EndDrawerCoverResize(commit: true);
        Assert.Equal(3, viewModel.DrawerCoverColumns);
        Assert.Equal(8, viewModel.DrawerCoverTiles.Count);
        Assert.Same(firstTile, viewModel.DrawerCoverTiles[0]);

        viewModel.ResizeDrawerCover(cellWidth + inset, (3 * cellHeight) + inset);
        viewModel.BeginDrawerCoverResize();
        viewModel.PreviewDrawerCoverResize(cellWidth + inset, (2 * cellHeight) + inset);
        Assert.Equal(1, viewModel.DrawerCoverDisplayColumns);
        Assert.Equal(2, viewModel.DrawerCoverDisplayRows);
        Assert.Equal(2, viewModel.DrawerCoverTiles.Count);
        Assert.Same(expandTile, viewModel.DrawerCoverTiles[^1]);
        viewModel.EndDrawerCoverResize(commit: true);
        Assert.Equal(1, viewModel.DrawerCoverColumns);
        Assert.Equal(2, viewModel.DrawerCoverRows);
    }

    [Fact]
    public async Task SizeSettingsViewModel_PersistsFixedModeAndBroadcasts()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, _) = await CreateDrawerServiceAsync(root);
            var box = new Box(
                Guid.NewGuid(),
                "普通收纳盒",
                BoxType.Normal,
                Path.Combine(root, "box"),
                0,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
            var viewModel = new BoxSizeSettingsViewModel(drawerService, new RecordingLogger());
            var boxViewModel = new BoxViewModel(box, drawerService, BoxVisualStyle.Modern, false);
            var broadcasts = new List<BoxSizeModeChangedMessage>();
            WeakReferenceMessenger.Default.Register<BoxSizeModeChangedMessage>(
                this,
                (recipient, message) => broadcasts.Add(message));

            viewModel.SetTargetBox(boxViewModel);
            Assert.Equal(boxViewModel, viewModel.SelectedBox);
            await viewModel.WaitForPendingLoadsAsync().WaitAsync(TimeSpan.FromSeconds(10));

            await viewModel.UseFixedModeCommand.ExecuteAsync(null);

            Assert.True(viewModel.IsFixedMode);
            Assert.Equal(
                "Fixed:4:4",
                await drawerService.GetSettingAsync(BoxViewModel.GetSizeModeSettingKey(box.Id)));
            // 共享静态 Messenger 且测试类并行：按盒子过滤，避免收到其他测试的广播。
            var broadcast = Assert.Single(broadcasts, message => message.BoxId == box.Id);
            Assert.Equal((box.Id, true, 4, 4), (broadcast.BoxId, broadcast.IsFixed, broadcast.Columns, broadcast.Rows));

            await viewModel.UseAdaptiveModeCommand.ExecuteAsync(null);

            Assert.False(viewModel.IsFixedMode);
            Assert.Equal(
                "Adaptive",
                await drawerService.GetSettingAsync(BoxViewModel.GetSizeModeSettingKey(box.Id)));
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<BoxSizeModeChangedMessage>(this);
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task SizeSettingsViewModel_EnforcesOccupiedExtentAsLowerBound()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, _) = await CreateDrawerServiceAsync(root);
            var box = new Box(
                Guid.NewGuid(),
                "普通收纳盒",
                BoxType.Normal,
                Path.Combine(root, "box"),
                0,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
            var viewModel = new BoxSizeSettingsViewModel(drawerService, new RecordingLogger());
            var boxViewModel = new BoxViewModel(box, drawerService, BoxVisualStyle.Modern, false);

            viewModel.SetTargetBox(boxViewModel);
            await viewModel.WaitForPendingLoadsAsync().WaitAsync(TimeSpan.FromSeconds(10));

            // 桌面盒窗口上报内容实际占用 6 × 2 格。
            WeakReferenceMessenger.Default.Send(new BoxGridExtentChangedMessage(box.Id, 6, 2));

            Assert.Equal((6, 2), viewModel.SelectedExtent);

            // 切到固定模式时，列数自动抬到占用下限。
            await viewModel.UseFixedModeCommand.ExecuteAsync(null);

            Assert.True(viewModel.IsFixedMode);
            Assert.Equal(6, viewModel.FixedColumns);
            Assert.Equal(4, viewModel.FixedRows);
            Assert.False(viewModel.CanDecreaseColumns);
            Assert.True(viewModel.CanDecreaseRows);

            // 下限校验拒绝小于占用范围的尺寸。
            await viewModel.DecreaseRowsCommand.ExecuteAsync(null);
            await viewModel.DecreaseRowsCommand.ExecuteAsync(null);

            Assert.Equal(2, viewModel.FixedRows);
            Assert.False(viewModel.CanDecreaseRows);
            Assert.Equal(
                "Fixed:6:2",
                await drawerService.GetSettingAsync(BoxViewModel.GetSizeModeSettingKey(box.Id)));
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Theory]
    [InlineData(BoxType.Todo)]
    [InlineData(BoxType.Drawer)]
    public async Task SizeSettingsViewModel_IgnoresBoxesWithoutFixedSizeSupport(BoxType type)
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, _) = await CreateDrawerServiceAsync(root);
            var box = new Box(
                Guid.NewGuid(), "非网格", type, null, 1,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            var viewModel = new BoxSizeSettingsViewModel(drawerService, new RecordingLogger());

            viewModel.SetTargetBox(
                new BoxViewModel(box, drawerService, BoxVisualStyle.Modern, false));

            Assert.Null(viewModel.SelectedBox);
            Assert.False(viewModel.HasSelection);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task FixedBox_StopsImportingWhenFull()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = await drawerService.CreateBoxAsync("固定盒", BoxType.Normal);
            var viewModel = new DesktopBoxViewModel(
                box,
                drawerService,
                new TodoService(repository),
                new NoOpFileLauncher(),
                new WitchDrawer.Native.Files.ShellChangeNotifierService(),
                new RecordingLogger(),
                BoxVisualStyle.Modern);
            viewModel.ApplySizeMode(new BoxSizeModeState(true, 1, 2));
            await viewModel.LoadAsync();

            var sourceDir = Path.Combine(root, "source");
            Directory.CreateDirectory(sourceDir);
            var files = Enumerable.Range(1, 3)
                .Select(index =>
                {
                    var path = Path.Combine(sourceDir, $"file{index}.txt");
                    File.WriteAllText(path, "payload");
                    return path;
                })
                .ToArray();

            var importedIds = await viewModel.ImportPathsAsync(files, null, null);

            // 硬约束：1×2 只能装 2 项，第 3 个文件保持原样。
            Assert.Equal(2, importedIds.Count);
            Assert.Equal(2, viewModel.Items.Count);
            Assert.Equal("已收纳 2 项，盒子已满", viewModel.StatusText);
            Assert.True(File.Exists(Path.Combine(sourceDir, "file3.txt")));

            Assert.False(viewModel.HasFreeSlotForDrop());
            Assert.False(viewModel.TryGetAvailableDropSlot(0, 0, null, out _));

            // 画布按内容计算；1×2 装满时恰好等于 1×2 格。
            Assert.Equal(
                viewModel.LayoutSettings.ItemSlotWidth,
                viewModel.GridCanvasWidth);
            Assert.Equal(
                2 * viewModel.LayoutSettings.ItemSlotHeight,
                viewModel.GridCanvasHeight);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task FixedBox_ClampsDropSlotIntoBounds()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = await drawerService.CreateBoxAsync("固定盒", BoxType.Normal);
            var viewModel = new DesktopBoxViewModel(
                box,
                drawerService,
                new TodoService(repository),
                new NoOpFileLauncher(),
                new WitchDrawer.Native.Files.ShellChangeNotifierService(),
                new RecordingLogger(),
                BoxVisualStyle.Modern);
            viewModel.ApplySizeMode(new BoxSizeModeState(true, 2, 1));
            await viewModel.LoadAsync();

            var sourceDir = Path.Combine(root, "source");
            Directory.CreateDirectory(sourceDir);
            var file = Path.Combine(sourceDir, "file.txt");
            File.WriteAllText(file, "payload");
            await viewModel.ImportPathsAsync([file]);

            // 目标格越界时钳制回边界内的空位。
            Assert.True(viewModel.TryGetAvailableDropSlot(9, 9, null, out var slot));
            Assert.Equal((1, 0), slot);
            Assert.True(viewModel.HasFreeSlotForDrop());

            // 删除一项后恢复可放入（位置来自持久化的格子坐标）。
            var item = viewModel.Items.Single();
            await viewModel.DeleteItemCommand.ExecuteAsync(item);

            Assert.Empty(viewModel.Items);
            Assert.True(viewModel.TryGetAvailableDropSlot(0, 0, null, out var freedSlot));
            Assert.Equal((0, 0), freedSlot);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task DragExpansion_KeepsExpandedSlotWhilePointerInsideBox()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = await drawerService.CreateBoxAsync("普通盒", BoxType.Normal);
            var viewModel = new DesktopBoxViewModel(
                box,
                drawerService,
                new TodoService(repository),
                new NoOpFileLauncher(),
                new WitchDrawer.Native.Files.ShellChangeNotifierService(),
                new RecordingLogger(),
                BoxVisualStyle.Modern);

            var sourceDir = Path.Combine(root, "source");
            Directory.CreateDirectory(sourceDir);
            var file = Path.Combine(sourceDir, "a.txt");
            File.WriteAllText(file, "payload");
            await viewModel.ImportPathsAsync([file]);
            Assert.Single(viewModel.Items);

            var slot = viewModel.LayoutSettings.ItemSlotWidth;   // 6x6 = 37
            var contentRight = slot;                             // 1 项占 1 列
            // 经过右缘阈值（contentRight - 14）→ 扩展出第 2 列。
            var expanded = viewModel.GetGridSlot(contentRight - 5, 10, 200, 200);
            Assert.Equal(1, expanded.Column);
            viewModel.ShowDragPreview(expanded.Column, expanded.Row);

            // 冻结窗：画布刚改尺寸的 120ms 内坐标读取不可信，保持扩展格不收缩。
            var kept = viewModel.GetGridSlot(10, 10, 200, 200);
            Assert.Equal(1, kept.Column);

            // 冻结窗结束后正常跟随指针：撤回内容区深处即可收缩（第一格依然容易瞄准）。
            await Task.Delay(200);
            var followed = viewModel.GetGridSlot(10, 10, 200, 200);
            Assert.Equal(0, followed.Column);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task SizeSettingsViewModel_SwitchingTargetResetsStateImmediately()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, _) = await CreateDrawerServiceAsync(root);
            var fixedBox = new Box(
                Guid.NewGuid(), "固定盒", BoxType.Normal, Path.Combine(root, "a"), 0,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            var freshBox = new Box(
                Guid.NewGuid(), "新盒", BoxType.Normal, Path.Combine(root, "b"), 1,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            await drawerService.SetSettingAsync(
                BoxViewModel.GetSizeModeSettingKey(fixedBox.Id), "Fixed:6:3");
            var viewModel = new BoxSizeSettingsViewModel(drawerService, new RecordingLogger());

            viewModel.SetTargetBox(new BoxViewModel(fixedBox, drawerService, BoxVisualStyle.Modern, false));
            await viewModel.WaitForPendingLoadsAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(viewModel.IsFixedMode);
            Assert.Equal(6, viewModel.FixedColumns);
            Assert.Equal(3, viewModel.FixedRows);

            // 切换目标的瞬间必须同步回到自适应默认值，绝不残留上一个盒子的状态。
            viewModel.SetTargetBox(new BoxViewModel(freshBox, drawerService, BoxVisualStyle.Modern, false));

            Assert.False(viewModel.IsFixedMode);
            Assert.Equal(BoxSizeModeState.Adaptive.Columns, viewModel.FixedColumns);
            Assert.Equal(BoxSizeModeState.Adaptive.Rows, viewModel.FixedRows);

            // 新盒子没有已保存状态，异步加载完成后保持自适应默认值。
            await viewModel.WaitForPendingLoadsAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(viewModel.IsFixedMode);
            Assert.Equal(BoxSizeModeState.Adaptive.Columns, viewModel.FixedColumns);
            Assert.Equal(BoxSizeModeState.Adaptive.Rows, viewModel.FixedRows);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task SizeSettingsViewModel_SwitchingTargetDuringLoadDoesNotLeakStaleState()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, _) = await CreateDrawerServiceAsync(root);
            var fixedBox = new Box(
                Guid.NewGuid(), "固定盒", BoxType.Normal, Path.Combine(root, "a"), 0,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            var freshBox = new Box(
                Guid.NewGuid(), "新盒", BoxType.Normal, Path.Combine(root, "b"), 1,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            await drawerService.SetSettingAsync(
                BoxViewModel.GetSizeModeSettingKey(fixedBox.Id), "Fixed:6:3");
            var viewModel = new BoxSizeSettingsViewModel(drawerService, new RecordingLogger());

            // 不等固定盒的加载完成就切走：过期的加载结果不得覆盖新目标的已重置状态。
            viewModel.SetTargetBox(new BoxViewModel(fixedBox, drawerService, BoxVisualStyle.Modern, false));
            viewModel.SetTargetBox(new BoxViewModel(freshBox, drawerService, BoxVisualStyle.Modern, false));
            await viewModel.WaitForPendingLoadsAsync().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(viewModel.IsFixedMode);
            Assert.Equal(BoxSizeModeState.Adaptive.Columns, viewModel.FixedColumns);
            Assert.Equal(BoxSizeModeState.Adaptive.Rows, viewModel.FixedRows);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task ImportPathsAsync_PartialFailureRefreshesAndReturnsSuccessfulItems()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, repository) = await CreateDrawerServiceAsync(root);
            var box = await service.CreateBoxAsync("batch", BoxType.Normal);
            var viewModel = new DesktopBoxViewModel(box, service, new TodoService(repository),
                new NoOpFileLauncher(), new WitchDrawer.Native.Files.ShellChangeNotifierService(),
                new RecordingLogger(), BoxVisualStyle.Modern);
            await viewModel.LoadAsync();
            var source = Path.Combine(root, "source.txt");
            var blocked = Path.Combine(root, "blocked.txt");
            File.WriteAllText(source, "success");
            File.WriteAllText(blocked, "keep");
            var events = 0;
            service.Changes.ContentChanged += (_, _) => events++;
            using var fileLock = new FileStream(blocked, FileMode.Open, FileAccess.Read, FileShare.None);

            var importedIds = await viewModel.ImportPathsAsync([source, blocked], null, null);

            Assert.Single(importedIds);
            Assert.Single(viewModel.Items);
            Assert.Single(await service.GetItemsAsync(box.Id));
            Assert.False(File.Exists(source));
            Assert.True(File.Exists(blocked));
            Assert.Equal(1, events);
            Assert.Contains("已收纳 1 项", viewModel.StatusText);
            Assert.Contains("其余未导入", viewModel.StatusText);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Theory]
    [InlineData(DrawerItemSortMode.Free)]
    [InlineData(DrawerItemSortMode.Name)]
    public async Task DesktopBox_DragRefreshPreservesUnchangedIcons(DrawerItemSortMode sortMode)
    {
        var root = CreateTempRoot();
        try
        {
            var (service, repository) = await CreateDrawerServiceAsync(root);
            var box = await service.CreateBoxAsync("drag", BoxType.Normal);
            var sourceDirectory = Path.Combine(root, "source");
            Directory.CreateDirectory(sourceDirectory);
            var firstSource = Path.Combine(sourceDirectory, "a.txt");
            var nextSource = Path.Combine(sourceDirectory, "b.txt");
            await File.WriteAllTextAsync(firstSource, "first");
            await File.WriteAllTextAsync(nextSource, "next");
            await service.ImportPathAsync(box.Id, firstSource);
            var viewModel = new DesktopBoxViewModel(box, service, new TodoService(repository),
                new NoOpFileLauncher(), new WitchDrawer.Native.Files.ShellChangeNotifierService(),
                new RecordingLogger(), BoxVisualStyle.Modern);
            viewModel.ApplyDrawerSortMode(sortMode);
            await viewModel.LoadAsync();
            var retained = Assert.Single(viewModel.Items);
            var notifications = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
            viewModel.Items.CollectionChanged += (_, args) => notifications.Add(args.Action);

            await viewModel.LoadAsync();
            Assert.Empty(notifications);
            var layoutVersion = viewModel.GridLayoutVersion;
            var previewNotifications = new List<string?>();
            viewModel.PropertyChanged += (_, args) => previewNotifications.Add(args.PropertyName);
            viewModel.ShowDragPreview(2, 0);
            var expandedWidth = viewModel.GridCanvasWidth;
            previewNotifications.Clear();
            viewModel.ShowDragPreview(2, 0);
            Assert.Empty(previewNotifications);
            viewModel.ShowDragPreview(3, 0);
            Assert.True(viewModel.GridCanvasWidth > expandedWidth);
            viewModel.HideDragPreview();
            Assert.True(viewModel.GridCanvasWidth < expandedWidth);
            previewNotifications.Clear();
            viewModel.HideDragPreview();
            Assert.Empty(previewNotifications);
            viewModel.ShowDragPreviewAt(10, 20, 30, 40);
            previewNotifications.Clear();
            viewModel.ShowDragPreviewAt(10, 20, 30, 40);
            Assert.Empty(previewNotifications);
            viewModel.ShowDragPreviewAt(20, 20, 30, 40);
            Assert.Equal(20, viewModel.DragPreviewLeft);
            viewModel.HideDragPreview();
            Assert.Equal(layoutVersion, viewModel.GridLayoutVersion);
            Assert.True(await viewModel.DropDrawerItemAsync(retained.Id, 2, 0));
            if (sortMode == DrawerItemSortMode.Free)
            {
                Assert.Equal(2, retained.GridColumn);
                Assert.NotEqual(layoutVersion, viewModel.GridLayoutVersion);
            }
            Assert.Empty(notifications);
            var imported = Assert.Single(await viewModel.ImportPathsAsync([nextSource], 1, 0));
            Assert.Same(retained, viewModel.Items.Single(item => item.Id == retained.Id));
            Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Add], notifications);

            var exportedPath = await service.ExportItemToDirectoryAsync(imported, sourceDirectory);
            await viewModel.LoadAsync();
            Assert.Same(retained, Assert.Single(viewModel.Items));
            Assert.Equal("next", await File.ReadAllTextAsync(exportedPath));
            Assert.Equal([
                System.Collections.Specialized.NotifyCollectionChangedAction.Add,
                System.Collections.Specialized.NotifyCollectionChangedAction.Remove
            ], notifications);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    private static string CreateTempRoot() =>
        Path.Combine(Path.GetTempPath(), "WitchDrawerTests", Guid.NewGuid().ToString("N"));

    private static async Task<(DrawerService Service, DrawerRepository Repository)> CreateDrawerServiceAsync(
        string root)
    {
        var paths = new AppPaths(root);
        var repository = new DrawerRepository(paths.DatabasePath);
        var drawerService = new DrawerService(paths, repository);
        await drawerService.InitializeAsync();
        return (drawerService, repository);
    }

    private static void CleanupTempRoot(string root)
    {
        // 构造期 fire-and-forget 的异步读取可能仍持有 SQLite 文件句柄，重试等待释放。
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 9)
            {
                Thread.Sleep(100);
            }
        }
    }

    private sealed class NoOpFileLauncher : IFileLauncher
    {
        public Task OpenAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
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

public sealed class FixedModeImportEnforcementTests
{
    [Fact]
    public async Task MainWindowImport_RespectsFixedBoxCapacity()
    {
        var root = CreateTempRoot();
        try
        {
            var paths = new AppPaths(root);
            var repository = new DrawerRepository(paths.DatabasePath);
            var drawerService = new DrawerService(paths, repository);
            await drawerService.InitializeAsync();
            var logger = new RecordingLogger();
            var launcher = new NoOpFileLauncher();
            var visualStyleStore = new BoxVisualStyleStore(drawerService, logger);
            var quickPanel = new QuickPanelViewModel(drawerService, launcher, logger, visualStyleStore);
            var viewModel = MainViewModelFactory.Create(
                drawerService,
                new TodoService(repository),
                launcher,
                new WitchDrawer.Native.Files.ShellChangeNotifierService(),
                logger,
                quickPanel,
                new UpdateService(logger),
                visualStyleStore,
                new BoxPositionLockStateStore(drawerService, logger),
                paths,
                new DataStorageMigrationService(
                    paths,
                    repository,
                    new StorageLocationStore(Path.Combine(root, "storage-location.json"))),
                new AutoHideSettingsStore(drawerService));

            await viewModel.LoadCommand.ExecuteAsync(null);
            await viewModel.CreateNormalBoxCommand.ExecuteAsync(null);
            var box = viewModel.SelectedBox!;
            Assert.NotNull(box);

            // 等选中盒的尺寸状态异步加载就位（否则写入守卫会拒绝模式切换）。
            await viewModel.BoxSizeSettings.WaitForPendingLoadsAsync().WaitAsync(TimeSpan.FromSeconds(10));

            // 选中即成为尺寸设置目标；切成固定 1×1（容量 1）。
            await viewModel.BoxSizeSettings.UseFixedModeCommand.ExecuteAsync(null);
            await viewModel.BoxSizeSettings.DecreaseColumnsCommand.ExecuteAsync(null);
            await viewModel.BoxSizeSettings.DecreaseColumnsCommand.ExecuteAsync(null);
            await viewModel.BoxSizeSettings.DecreaseColumnsCommand.ExecuteAsync(null);
            await viewModel.BoxSizeSettings.DecreaseRowsCommand.ExecuteAsync(null);
            await viewModel.BoxSizeSettings.DecreaseRowsCommand.ExecuteAsync(null);
            await viewModel.BoxSizeSettings.DecreaseRowsCommand.ExecuteAsync(null);
            Assert.True(viewModel.BoxSizeSettings.IsFixedMode);
            Assert.Equal(1, viewModel.BoxSizeSettings.FixedColumns);
            Assert.Equal(1, viewModel.BoxSizeSettings.FixedRows);

            var sourceDir = Path.Combine(root, "source");
            Directory.CreateDirectory(sourceDir);
            var files = new[] { "a.txt", "b.txt" }
                .Select(name =>
                {
                    var path = Path.Combine(sourceDir, name);
                    File.WriteAllText(path, "payload");
                    return path;
                })
                .ToArray();

            await viewModel.ImportPathsAsync(files);

            // 容量 1：只导入 1 项，另一项保持原样并有明确提示。
            var items = await drawerService.GetItemsAsync(box.Id);
            Assert.Single(items);
            Assert.Contains("已满", viewModel.StatusText);
            Assert.True(File.Exists(files[1]));
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task FixedBox_LoadPacksUnslottedItemsIntoFixedBounds()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = await drawerService.CreateBoxAsync("固定盒", BoxType.Normal);

            // 模拟无约束入口写入的项目：无格位（GridColumn/Row 为 null）。
            var sourceDir = Path.Combine(root, "source");
            Directory.CreateDirectory(sourceDir);
            foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
            {
                var path = Path.Combine(sourceDir, name);
                File.WriteAllText(path, "payload");
                await drawerService.ImportPathAsync(box.Id, path);
            }

            var viewModel = new DesktopBoxViewModel(
                box,
                drawerService,
                new TodoService(repository),
                new NoOpFileLauncher(),
                new WitchDrawer.Native.Files.ShellChangeNotifierService(),
                new RecordingLogger(),
                BoxVisualStyle.Modern);
            viewModel.ApplySizeMode(new BoxSizeModeState(true, 2, 1));
            await viewModel.LoadAsync();

            // 全部项目都必须排进 2×1 边界内（超容量的退化为边界内重叠，绝不丢到窗口外）。
            Assert.Equal(3, viewModel.Items.Count);
            Assert.All(viewModel.Items, item =>
            {
                Assert.InRange(item.GridColumn, 0, 1);
                Assert.Equal(0, item.GridRow);
            });
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    private static string CreateTempRoot() =>
        Path.Combine(Path.GetTempPath(), "WitchDrawerTests", Guid.NewGuid().ToString("N"));

    private static async Task<(DrawerService Service, DrawerRepository Repository)> CreateDrawerServiceAsync(
        string root)
    {
        var paths = new AppPaths(root);
        var repository = new DrawerRepository(paths.DatabasePath);
        var drawerService = new DrawerService(paths, repository);
        await drawerService.InitializeAsync();
        return (drawerService, repository);
    }

    private static void CleanupTempRoot(string root)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 9)
            {
                Thread.Sleep(100);
            }
        }
    }

    private sealed class NoOpFileLauncher : IFileLauncher
    {
        public Task OpenAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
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
