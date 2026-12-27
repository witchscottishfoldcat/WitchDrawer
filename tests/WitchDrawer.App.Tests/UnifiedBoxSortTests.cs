using System.IO;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Core;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.App.Tests;

/// <summary>
/// 统一排序（自由/名称/大小/类型/修改日期）的显示与自由布局记忆测试。
/// </summary>
public sealed class UnifiedBoxSortTests
{
    [Fact]
    public async Task NameSort_ArrangesItemsRowFirstInNameOrder()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = await drawerService.CreateBoxAsync("普通盒", BoxType.Normal);
            // 故意以非名称序、散乱格位导入。
            var beta = CreateSourceFile(root, "beta.txt");
            var alpha = CreateSourceFile(root, "alpha.txt");
            var gamma = CreateSourceFile(root, "gamma.txt");
            await drawerService.ImportPathAsync(box.Id, beta, 3, 1);
            await drawerService.ImportPathAsync(box.Id, alpha, 0, 2);
            await drawerService.ImportPathAsync(box.Id, gamma, 1, 0);

            var viewModel = CreateViewModel(box, drawerService, repository);
            viewModel.ApplyDrawerSortMode(DrawerItemSortMode.Name);
            await viewModel.LoadAsync();

            // 名称序 + 行优先（默认 wrap ≥ 4 列，单行排开）。
            Assert.Equal(
                new[] { "alpha.txt", "beta.txt", "gamma.txt" },
                viewModel.Items.Select(item => item.DisplayName).ToArray());
            Assert.Equal(
                new[] { (0, 0), (1, 0), (2, 0) },
                viewModel.Items.Select(item => (item.GridColumn, item.GridRow)).ToArray());
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task SwitchingBackToFree_RestoresRememberedFreeLayout()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = await drawerService.CreateBoxAsync("普通盒", BoxType.Normal);
            var beta = CreateSourceFile(root, "beta.txt");
            var alpha = CreateSourceFile(root, "alpha.txt");
            var betaItem = await drawerService.ImportPathAsync(box.Id, beta, 3, 1);
            var alphaItem = await drawerService.ImportPathAsync(box.Id, alpha, 0, 2);

            var viewModel = CreateViewModel(box, drawerService, repository);
            await viewModel.LoadAsync();
            Assert.Equal((3, 1), (viewModel.Items.Single(i => i.Id == betaItem.Id).GridColumn,
                viewModel.Items.Single(i => i.Id == betaItem.Id).GridRow));

            // 切到名称排序：行优先重排。
            viewModel.ApplyDrawerSortMode(DrawerItemSortMode.Name);
            await viewModel.LoadAsync();
            Assert.Equal(
                new[] { "alpha.txt", "beta.txt" },
                viewModel.Items.Select(item => item.DisplayName).ToArray());

            // 切回自由：精确恢复切走前的自由布局。
            viewModel.ApplyDrawerSortMode(DrawerItemSortMode.Free);
            await viewModel.LoadAsync();

            Assert.Equal(
                (3, 1),
                (viewModel.Items.Single(i => i.Id == betaItem.Id).GridColumn,
                    viewModel.Items.Single(i => i.Id == betaItem.Id).GridRow));
            Assert.Equal(
                (0, 2),
                (viewModel.Items.Single(i => i.Id == alphaItem.Id).GridColumn,
                    viewModel.Items.Single(i => i.Id == alphaItem.Id).GridRow));
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task SortedMode_ImportWritesNoGridPosition_AndFreeLayoutStaysIntact()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = await drawerService.CreateBoxAsync("普通盒", BoxType.Normal);
            var beta = CreateSourceFile(root, "beta.txt");
            var alphaItem = await drawerService.ImportPathAsync(
                box.Id, CreateSourceFile(root, "alpha.txt"), 2, 1);
            await drawerService.ImportPathAsync(box.Id, beta, 0, 0);

            var viewModel = CreateViewModel(box, drawerService, repository);
            viewModel.ApplyDrawerSortMode(DrawerItemSortMode.Name);
            await viewModel.LoadAsync();

            // 排序模式下经桌面盒导入：不写格位。
            var delta = CreateSourceFile(root, "delta.txt");
            await viewModel.ImportPathsAsync([delta]);

            var persisted = await drawerService.GetItemsAsync(box.Id);
            var deltaItem = persisted.Single(item => item.DisplayName == "delta.txt");
            Assert.True(deltaItem.GridColumn is null or < 0 || deltaItem.GridRow is null or < 0);

            // 切回自由：原有项目的自由布局不受影响，新项目分配空位。
            viewModel.ApplyDrawerSortMode(DrawerItemSortMode.Free);
            await viewModel.LoadAsync();

            Assert.Equal(
                (2, 1),
                (viewModel.Items.Single(i => i.Id == alphaItem.Id).GridColumn,
                    viewModel.Items.Single(i => i.Id == alphaItem.Id).GridRow));
            var deltaSlots = viewModel.Items
                .Where(item => item.Id != deltaItem.Id)
                .Select(item => (item.GridColumn, item.GridRow))
                .ToHashSet();
            var deltaSlot = viewModel.Items.Single(i => i.Id == deltaItem.Id);
            Assert.DoesNotContain((deltaSlot.GridColumn, deltaSlot.GridRow), deltaSlots);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task SortedMode_KeepsItsColumnCountAfterHidingAndRestarting()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = await drawerService.CreateBoxAsync("普通盒", BoxType.Normal);
            for (var index = 0; index < 7; index++)
                await drawerService.ImportPathAsync(box.Id, CreateSourceFile(root, $"{index}.txt"), index % 6, index / 6);

            var viewModel = CreateViewModel(box, drawerService, repository);
            await viewModel.LoadAsync();
            viewModel.ApplyDrawerSortMode(DrawerItemSortMode.Name);
            await viewModel.LoadAsync();
            Assert.Equal(5, viewModel.Items.Max(item => item.GridColumn));

            viewModel.ReleaseHiddenWindowItems();
            await viewModel.LoadAsync();
            Assert.Equal(5, viewModel.Items.Max(item => item.GridColumn));

            var restarted = CreateViewModel(box, drawerService, repository);
            restarted.ApplyDrawerSortMode(DrawerItemSortMode.Name);
            await restarted.LoadAsync();
            Assert.Equal(5, restarted.Items.Max(item => item.GridColumn));
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task SortedMode_SameBoxDropDoesNotRearrange()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = await drawerService.CreateBoxAsync("普通盒", BoxType.Normal);
            var alphaItem = await drawerService.ImportPathAsync(
                box.Id, CreateSourceFile(root, "alpha.txt"), 0, 0);
            await drawerService.ImportPathAsync(box.Id, CreateSourceFile(root, "beta.txt"), 1, 0);

            var viewModel = CreateViewModel(box, drawerService, repository);
            viewModel.ApplyDrawerSortMode(DrawerItemSortMode.Name);
            await viewModel.LoadAsync();

            var before = (viewModel.Items.Single(i => i.Id == alphaItem.Id).GridColumn,
                viewModel.Items.Single(i => i.Id == alphaItem.Id).GridRow);

            var result = await viewModel.DropDrawerItemAsync(alphaItem.Id, 5, 5);

            Assert.True(result);
            var after = (viewModel.Items.Single(i => i.Id == alphaItem.Id).GridColumn,
                viewModel.Items.Single(i => i.Id == alphaItem.Id).GridRow);
            Assert.Equal(before, after);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task MappingListDrop_ReordersAtHoveredIndexAndPersistsAllGridPositions()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var box = await drawerService.CreateBoxAsync("映射盒", BoxType.Mapping);
            var alpha = await drawerService.ImportPathAsync(
                box.Id, CreateSourceFile(root, "alpha.txt"), 0, 0);
            await drawerService.ImportPathAsync(
                box.Id, CreateSourceFile(root, "beta.txt"), 1, 0);
            await drawerService.ImportPathAsync(
                box.Id, CreateSourceFile(root, "gamma.txt"), 0, 1);

            var viewModel = CreateViewModel(box, drawerService, repository);
            await viewModel.LoadAsync();
            await viewModel.UseMappingListModeCommand.ExecuteAsync(null);

            var originalSlots = viewModel.Items
                .Select(item => (item.GridColumn, item.GridRow))
                .ToHashSet();
            var moved = await viewModel.DropDrawerItemAsync(alpha.Id, 0, 2);

            Assert.True(moved);
            Assert.Equal(
                new[] { "beta.txt", "gamma.txt", "alpha.txt" },
                viewModel.Items.Select(item => item.DisplayName).ToArray());
            Assert.True(originalSlots.SetEquals(
                viewModel.Items.Select(item => (item.GridColumn, item.GridRow))));

            var reloaded = CreateViewModel(box, drawerService, repository);
            await reloaded.LoadAsync();
            Assert.Equal(
                new[] { "beta.txt", "gamma.txt", "alpha.txt" },
                reloaded.Items.Select(item => item.DisplayName).ToArray());
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Fact]
    public async Task MappingListWidth_IsClampedAndPersistedPerBox()
    {
        var root = CreateTempRoot();
        try
        {
            var (drawerService, repository) = await CreateDrawerServiceAsync(root);
            var firstBox = await drawerService.CreateBoxAsync("映射盒一", BoxType.Mapping);
            var secondBox = await drawerService.CreateBoxAsync("映射盒二", BoxType.Mapping);
            var first = CreateViewModel(firstBox, drawerService, repository);

            first.ResizeMappingListWidth(412.5);
            await first.SaveMappingListWidthAsync();

            var restored = CreateViewModel(firstBox, drawerService, repository);
            await restored.LoadMappingListWidthAsync();
            var untouched = CreateViewModel(secondBox, drawerService, repository);
            await untouched.LoadMappingListWidthAsync();

            Assert.Equal(412.5, restored.MappingListWidth);
            Assert.Equal(untouched.LayoutSettings.MappingListWidth, untouched.MappingListWidth);
            restored.ResizeMappingListWidth(double.PositiveInfinity);
            Assert.Equal(
                restored.LayoutSettings.MappingListWidth,
                restored.MappingListWidth);
            restored.ResizeMappingListWidth(5000);
            Assert.Equal(DesktopBoxViewModel.MaximumMappingListWidth, restored.MappingListWidth);
        }
        finally
        {
            CleanupTempRoot(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MappingListInsertion_UsesListIndexForExternalAndCrossBoxDrops(bool crossBox)
    {
        var root = CreateTempRoot();
        try
        {
            var (service, repo) = await CreateDrawerServiceAsync(root);
            var box = await service.CreateBoxAsync("target", BoxType.Mapping);
            foreach (var (name, column) in new[] { ("a.txt", 0), ("b.txt", 1), ("c.txt", 3) })
                await service.ImportPathAsync(box.Id, CreateSourceFile(root, name), column, 0);
            var vm = CreateViewModel(box, service, repo);
            await vm.LoadAsync();
            await vm.UseMappingListModeCommand.ExecuteAsync(null);
            var first = CreateSourceFile(root, "d.txt");
            string[] expected;
            if (crossBox)
            {
                var source = await service.CreateBoxAsync("source", BoxType.Mapping);
                var reference = await service.ImportPathAsync(source.Id, first);
                Assert.True(await vm.DropDrawerItemAsync(reference.Id, 0, 0, source.Id));
                Assert.Empty(await service.GetItemsAsync(source.Id));
                expected = ["d.txt", "a.txt", "b.txt", "c.txt"];
            }
            else
            {
                var second = CreateSourceFile(root, "e.txt");
                Assert.Equal(2, (await vm.ImportPathsAsync([first, second], 0, 1)).Count);
                Assert.True(File.Exists(second));
                expected = ["a.txt", "d.txt", "e.txt", "b.txt", "c.txt"];
            }
            Assert.True(File.Exists(first));
            Assert.Equal(expected, vm.Items.Select(item => item.DisplayName));
            var persisted = await service.GetItemsAsync(box.Id);
            Assert.Equal(expected, persisted.Select(item => item.DisplayName));
            Assert.Equal(expected.Length, persisted.Select(i => (i.GridColumn, i.GridRow)).Distinct().Count());
            Assert.All(persisted, item => Assert.Null(item.StoredPath));
        }
        finally { CleanupTempRoot(root); }
    }

    [Fact]
    public async Task LargeAdaptiveDrop_PlansSlotsWithoutRepeatedlyScanningTheGrowingGrid()
    {
        var root = CreateTempRoot();
        try
        {
            var (service, repo) = await CreateDrawerServiceAsync(root);
            var box = await service.CreateBoxAsync("large", BoxType.Normal);
            var vm = CreateViewModel(box, service, repo);
            await vm.LoadAsync();
            // The missing first entry stops Core immediately. Measure only synchronous
            // slot planning before the first await, excluding file operations and WPF rendering.
            var paths = Enumerable.Repeat(Path.Combine(root, "missing"), 30_000).ToArray();
            await vm.ImportPathsAsync(paths.Take(10), 0, 0);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var import = vm.ImportPathsAsync(paths, 0, 0);
            timer.Stop();
            Assert.Empty(await import);
            Assert.True(timer.Elapsed < TimeSpan.FromMilliseconds(400), $"Planning took {timer.Elapsed}");
        }
        finally { CleanupTempRoot(root); }
    }

    private static DesktopBoxViewModel CreateViewModel(
        Box box,
        DrawerService drawerService,
        DrawerRepository repository) =>
        new(
            box,
            drawerService,
            new TodoService(repository),
            new NoOpFileLauncher(),
            new WitchDrawer.Native.Files.ShellChangeNotifierService(),
            new RecordingLogger(),
            BoxVisualStyle.Modern);

    private static string CreateSourceFile(string root, string name)
    {
        var directory = Path.Combine(root, "sources");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "payload");
        return path;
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
