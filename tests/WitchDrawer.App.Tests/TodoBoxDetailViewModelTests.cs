using System.IO;
using System.Windows.Threading;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Core;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.App.Tests;

public sealed class TodoBoxDetailViewModelTests
{
    [Fact]
    public async Task LoadAsync_SeparatesActiveAndCompletedTodos()
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        var active = await workspace.TodoService.AddTodoAsync(
            workspace.TodoBox.Id,
            "整理桌面");
        var completed = await workspace.TodoService.AddTodoAsync(
            workspace.TodoBox.Id,
            "清空下载目录");
        await workspace.TodoService.SetCompletedAsync(completed.Id, isCompleted: true);
        var viewModel = new TodoBoxDetailViewModel(
            workspace.TodoService,
            new RecordingLogger());

        await viewModel.LoadAsync(workspace.TodoBox.Id);

        Assert.Equal(workspace.TodoBox.Id, viewModel.BoxId);
        Assert.Equal(active.Id, Assert.Single(viewModel.ActiveTodos).Id);
        Assert.Equal(completed.Id, Assert.Single(viewModel.CompletedTodos).Id);
        Assert.Equal(1, viewModel.RemainingCount);
        Assert.Equal(1, viewModel.CompletedCount);
        Assert.Equal(2, viewModel.TotalCount);
        Assert.Equal(50, viewModel.CompletionPercentage);
    }

    [Fact]
    public async Task Commands_AddCompleteAndArchiveWithinSelectedTodoBox()
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        var otherBox = await workspace.DrawerService.CreateBoxAsync(
            "其他待办",
            BoxType.Todo);
        await workspace.TodoService.AddTodoAsync(otherBox.Id, "不应被改变");
        var viewModel = new TodoBoxDetailViewModel(
            workspace.TodoService,
            new RecordingLogger());
        var changeCount = 0;
        viewModel.ItemsChanged += (_, _) => changeCount++;
        await viewModel.LoadAsync(workspace.TodoBox.Id);

        viewModel.NewTodoTitle = "  写周报  ";
        await viewModel.AddTodoCommand.ExecuteAsync(null);
        var added = Assert.Single(viewModel.ActiveTodos);
        Assert.Equal("写周报", added.Title);

        await viewModel.ToggleTodoCommand.ExecuteAsync(added);
        var completed = Assert.Single(viewModel.CompletedTodos);
        Assert.Equal(added.Id, completed.Id);

        await viewModel.ArchiveCompletedCommand.ExecuteAsync(null);

        Assert.Empty(viewModel.ActiveTodos);
        Assert.Empty(viewModel.CompletedTodos);
        Assert.Equal(3, changeCount);
        Assert.Equal(
            added.Id,
            Assert.Single(
                await workspace.TodoService.GetArchivedTodosAsync(
                    workspace.TodoBox.Id)).Id);
        Assert.Single(await workspace.TodoService.GetTodosAsync(otherBox.Id));
    }

    [Fact]
    public async Task LoadAsync_WithNoBox_ClearsStateAndDisablesMutations()
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        await workspace.TodoService.AddTodoAsync(
            workspace.TodoBox.Id,
            "临时事项");
        var viewModel = new TodoBoxDetailViewModel(
            workspace.TodoService,
            new RecordingLogger());
        await viewModel.LoadAsync(workspace.TodoBox.Id);

        await viewModel.LoadAsync(null);

        Assert.Null(viewModel.BoxId);
        Assert.Empty(viewModel.ActiveTodos);
        Assert.Empty(viewModel.CompletedTodos);
        Assert.False(viewModel.AddTodoCommand.CanExecute(null));
        Assert.False(viewModel.ArchiveCompletedCommand.CanExecute(null));
    }

    [Fact]
    public async Task MainViewModel_SelectingTodoBoxRoutesToTodoDetail()
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        await workspace.TodoService.AddTodoAsync(
            workspace.TodoBox.Id,
            "主面板任务");
        var viewModel = CreateMainViewModel(workspace);
        await viewModel.LoadAsync();

        viewModel.SelectedBox = Assert.Single(
            viewModel.Boxes,
            box => box.Id == workspace.TodoBox.Id);
        await viewModel.RefreshContentAsync(BoxRefreshRequest.All);

        Assert.True(viewModel.IsSelectedTodoBox);
        Assert.False(viewModel.CanImportFiles);
        Assert.Empty(viewModel.Items);
        Assert.Equal(
            "主面板任务",
            Assert.Single(viewModel.TodoBoxDetail.ActiveTodos).Title);

        viewModel.SelectedBox = Assert.Single(
            viewModel.Boxes,
            box => box.Type == BoxType.Normal);
        await viewModel.RefreshContentAsync(BoxRefreshRequest.All);

        Assert.False(viewModel.IsSelectedTodoBox);
        Assert.True(viewModel.CanImportFiles);
        Assert.Null(viewModel.TodoBoxDetail.BoxId);
    }

    [Fact]
    public Task MainTodoMutations_FinishWhenTheirOwnRefreshIsAlreadyQueued() => RunOnStaAsync(async () =>
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        var main = CreateMainViewModel(workspace);
        await main.LoadAsync();
        main.SelectedBox = Assert.Single(main.Boxes, box => box.Id == workspace.TodoBox.Id);
        await main.WaitForPendingLoadsAsync();

        var dispatcher = Dispatcher.CurrentDispatcher;
        // Make the refresh reach the UI while the committing command still owns its gate.
        using var sync = new BoxContentSyncCoordinator(workspace.TodoService.Changes, [main],
            action => dispatcher.Invoke(action), new RecordingLogger());
        var detail = main.TodoBoxDetail;

        detail.NewTodoTitle = "Add once";
        await detail.AddTodoCommand.ExecuteAsync(null);
        await sync.WhenIdleAsync();
        Assert.Empty(detail.NewTodoTitle);
        Assert.False(detail.AddTodoCommand.CanExecute(null));

        var item = Assert.Single(detail.ActiveTodos);
        item.BeginEdit();
        item.EditTitle = "First saved title";
        await detail.SaveTodoCommand.ExecuteAsync(item);
        await sync.WhenIdleAsync();
        Assert.False(item.IsEditing);
        Assert.Equal("First saved title", item.Title);

        item.BeginEdit();
        Assert.Equal("First saved title", item.OriginalEditTitle);
        item.EditTitle = "Second saved title";
        await detail.SaveTodoCommand.ExecuteAsync(item);
        await sync.WhenIdleAsync();
        Assert.False(item.IsEditing);
        Assert.Equal("Second saved title", item.Title);

        await detail.DeleteTodoCommand.ExecuteAsync(item);
        await sync.WhenIdleAsync();
        Assert.Empty(detail.ActiveTodos);
        Assert.True(detail.UndoDeleteCommand.CanExecute(null));

        await detail.UndoDeleteCommand.ExecuteAsync(null);
        await sync.WhenIdleAsync();
        Assert.Equal(item.Id, Assert.Single(detail.ActiveTodos).Id);
        Assert.False(detail.Undo.IsAvailable);
    });

    [Fact]
    public Task MutationFromPreviousSelection_DoesNotInstallUndoAfterReturningToThatBox() => RunOnStaAsync(async () =>
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        var box = workspace.TodoBox;
        var other = await workspace.DrawerService.CreateBoxAsync("Another todo box", BoxType.Todo);
        await workspace.TodoService.AddTodoAsync(box.Id, "Delete while changing selection");
        var detail = new TodoBoxDetailViewModel(workspace.TodoService, new RecordingLogger());
        await detail.LoadAsync(box.Id);

        var dispatcher = Dispatcher.CurrentDispatcher;
        Task? selectionLoads = null;
        workspace.TodoService.Changes.ContentChanged += (_, _) => dispatcher.Invoke(() =>
        {
            var leave = detail.LoadAsync(other.Id);
            var returnToBox = detail.LoadAsync(box.Id);
            selectionLoads = Task.WhenAll(leave, returnToBox);
        });

        await detail.DeleteTodoCommand.ExecuteAsync(Assert.Single(detail.ActiveTodos));
        Assert.NotNull(selectionLoads);
        await selectionLoads;

        Assert.Equal(box.Id, detail.BoxId);
        Assert.Empty(detail.ActiveTodos);
        Assert.False(detail.Undo.IsAvailable);
    });

    [Fact]
    public async Task DesktopTodoCommands_ReenableDeleteAfterAddingAnItem()
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        var viewModel = new DesktopBoxViewModel(
            workspace.TodoBox,
            workspace.DrawerService,
            workspace.TodoService,
            new NoOpFileLauncher(),
            new WitchDrawer.Native.Files.ShellChangeNotifierService(),
            new RecordingLogger(),
            BoxVisualStyle.Modern);
        await viewModel.LoadAsync();

        viewModel.NewTodoTitle = "可以删除的待办";
        await viewModel.AddTodoCommand.ExecuteAsync(null);

        var added = Assert.Single(viewModel.TodoItems);
        added.BeginEdit();
        Assert.True(viewModel.DeleteTodoCommand.CanExecute(added));

        await viewModel.DeleteTodoCommand.ExecuteAsync(added);

        Assert.Empty(viewModel.TodoItems);
        Assert.True(viewModel.Undo.IsAvailable);
    }

    [Fact]
    public async Task DesktopTodoPanelSize_IsClampedAndPersistedPerBox()
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        var viewModel = new DesktopBoxViewModel(
            workspace.TodoBox,
            workspace.DrawerService,
            workspace.TodoService,
            new NoOpFileLauncher(),
            new WitchDrawer.Native.Files.ShellChangeNotifierService(),
            new RecordingLogger(),
            BoxVisualStyle.Modern);

        viewModel.ResizeTodoPanel(512.5, 436.25);
        await viewModel.SaveTodoPanelSizeAsync();

        var restored = new DesktopBoxViewModel(
            workspace.TodoBox,
            workspace.DrawerService,
            workspace.TodoService,
            new NoOpFileLauncher(),
            new WitchDrawer.Native.Files.ShellChangeNotifierService(),
            new RecordingLogger(),
            BoxVisualStyle.Modern);
        await restored.LoadTodoPanelSizeAsync();

        Assert.Equal(512.5, restored.TodoPanelWidth);
        Assert.Equal(436.25, restored.TodoPanelHeight);

        restored.ResizeTodoPanel(1, double.PositiveInfinity);
        Assert.Equal(DesktopBoxViewModel.MinimumTodoPanelWidth, restored.TodoPanelWidth);
        Assert.Equal(300, restored.TodoPanelHeight);

        restored.ResizeTodoPanel(5000, 5000);
        Assert.Equal(DesktopBoxViewModel.MaximumTodoPanelWidth, restored.TodoPanelWidth);
        Assert.Equal(DesktopBoxViewModel.MaximumTodoPanelHeight, restored.TodoPanelHeight);
    }

    [Fact]
    public async Task BothSurfaces_ReloadTheSameOrderAndKeepManualPositionsAcrossTimeSorts()
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        var box = workspace.TodoBox;
        var now = DateTimeOffset.UtcNow.AddDays(-5);
        var manual = new[] { "middle", "oldest", "newest" };
        var days = new[] { 1, 0, 2 };
        for (var i = 0; i < manual.Length; i++)
            await workspace.Repository.AddTodoAsync(new TodoItem(Guid.NewGuid(), box.Id, manual[i], false,
                i, now.AddDays(days[i]), now));

        var main = new TodoBoxDetailViewModel(workspace.TodoService, new RecordingLogger());
        var desktop = new DesktopBoxViewModel(box, workspace.DrawerService, workspace.TodoService,
            new NoOpFileLauncher(), new WitchDrawer.Native.Files.ShellChangeNotifierService(),
            new RecordingLogger(), BoxVisualStyle.Modern);
        await main.LoadAsync(box.Id);
        await main.MoveTodoAsync(main.ActiveTodos[2], main.ActiveTodos[0], after: false);
        await desktop.LoadAsync();
        Assert.Equal(["newest", "middle", "oldest"], desktop.TodoItems.Select(x => x.Title));

        await desktop.SetSortModeAsync(TodoSortMode.OldestFirst);
        await main.LoadAsync(box.Id);
        Assert.Equal(["oldest", "middle", "newest"], main.ActiveTodos.Select(x => x.Title));
        await main.SetSortModeAsync(TodoSortMode.NewestFirst);
        main.NewTodoTitle = "just created";
        await main.AddTodoCommand.ExecuteAsync(null);
        Assert.Equal("just created", main.ActiveTodos[0].Title);
        await desktop.LoadAsync();
        Assert.Equal(main.ActiveTodos.Select(x => x.Title), desktop.TodoItems.Select(x => x.Title));
        await desktop.ToggleTodoCommand.ExecuteAsync(desktop.TodoItems[0]);
        Assert.True(desktop.TodoItems[^1].IsCompleted);
        await desktop.SetSortModeAsync(TodoSortMode.Manual);
        await main.LoadAsync(box.Id);
        Assert.Equal(["newest", "middle", "oldest"], main.ActiveTodos.Select(x => x.Title));
        Assert.Equal("just created", Assert.Single(main.CompletedTodos).Title);
    }

    [Fact]
    public Task Archive_FiltersBySourceAndTitleAndPreservesCompletionOnRestore() => RunOnStaAsync(async () =>
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        var service = workspace.TodoService;
        var first = workspace.TodoBox;
        var other = await workspace.DrawerService.CreateBoxAsync("生活随记", BoxType.Todo);
        foreach (var box in new[] { first, other })
        {
            foreach (var title in new[] { "Project notes", "整理资料" })
            {
                var todo = await service.AddTodoAsync(box.Id, title);
                await service.SetCompletedAsync(todo.Id, true);
            }
            await service.ArchiveCompletedAsync(box.Id);
        }

        var archive = CreateMainViewModel(workspace).Archive;
        await archive.LoadAsync();
        Assert.Equal(4, archive.Rows.Count);
        Assert.Equal(2, archive.Sources.Count);
        archive.SourceId = first.Id;
        archive.Query = "  PROJECT  ";
        var row = Assert.Single(archive.Rows);
        Assert.NotNull(row.Heading);
        Assert.Equal(first.Id, row.Item.Model.BoxId);
        await archive.DeleteArchivedTodoCommand.ExecuteAsync(row.Item);
        Assert.Empty(archive.Rows);
        Assert.True(archive.ArchiveUndo.IsAvailable);
        await archive.UndoArchivedDeleteCommand.ExecuteAsync(null);
        Assert.Equal(row.Item.Id, Assert.Single(archive.Rows).Item.Id);
        await archive.RestoreArchivedTodoCommand.ExecuteAsync(archive.Rows[0].Item);
        Assert.Empty(archive.Rows);
        var restored = Assert.Single(await service.GetTodosAsync(first.Id));
        Assert.Equal(row.Item.Id, restored.Id);
        Assert.True(restored.IsCompleted);
        Assert.False(restored.IsArchived);
        archive.Query = string.Empty;
        await archive.RestoreArchivedTodoCommand.ExecuteAsync(Assert.Single(archive.Rows).Item);
        Assert.Null(archive.SourceId);
        Assert.Equal(2, archive.Rows.Count);
        Assert.All(archive.Rows, remaining => Assert.Equal(other.Id, remaining.Item.Model.BoxId));
    });

    [Fact]
    public Task Archive_LargeListPublishesOnlyCurrentSearch() => RunOnStaAsync(async () =>
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 260; index++)
        {
            await workspace.Repository.AddTodoAsync(new TodoItem(Guid.NewGuid(), workspace.TodoBox.Id,
                $"Task {index}", true, index, now, now, now, true, now));
        }
        var archive = CreateMainViewModel(workspace).Archive;
        await archive.LoadAsync();
        Assert.Equal(260, archive.Rows.Count);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        archive.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(archive.Rows)) published.TrySetResult();
        };
        archive.Query = "Task 1";
        archive.Query = "Task 259";
        await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Task 259", Assert.Single(archive.Rows).Item.Title);
    });

    [Fact]
    public Task Archive_DatesRegroupAfterFiltering() => RunOnStaAsync(async () =>
    {
        using var workspace = await TodoWorkspace.CreateAsync();
        var noon = DateTime.Today.AddHours(12);
        foreach (var (title, days) in new[] { ("A", 1), ("B", 1), ("B old", 3) })
        {
            var time = new DateTimeOffset(noon.AddDays(-days)).ToUniversalTime();
            await workspace.Repository.AddTodoAsync(new TodoItem(Guid.NewGuid(), workspace.TodoBox.Id, title,
                true, 0, time, time, time, true, time));
        }
        var archive = CreateMainViewModel(workspace).Archive;
        await archive.LoadAsync();
        Assert.Equal(3, archive.Rows.Count);
        Assert.NotNull(archive.Rows[0].Heading);
        Assert.Null(archive.Rows[1].Heading);
        Assert.NotNull(archive.Rows[2].Heading);
        archive.Query = "B";
        Assert.Equal(2, archive.Rows.Count);
        Assert.All(archive.Rows, row => Assert.NotNull(row.Heading));
        Assert.NotEqual(archive.Rows[0].Heading, archive.Rows[1].Heading);
    });

    private static MainViewModel CreateMainViewModel(TodoWorkspace workspace)
    {
        var logger = new RecordingLogger();
        var launcher = new NoOpFileLauncher();
        var visualStyleStore = new BoxVisualStyleStore(
            workspace.DrawerService,
            logger);
        var quickPanel = new QuickPanelViewModel(
            workspace.DrawerService,
            launcher,
            logger,
            visualStyleStore);
        return MainViewModelFactory.Create(
            workspace.DrawerService,
            workspace.TodoService,
            launcher,
            new WitchDrawer.Native.Files.ShellChangeNotifierService(),
            logger,
            quickPanel,
            new UpdateService(logger),
            visualStyleStore,
            new BoxPositionLockStateStore(workspace.DrawerService, logger),
            workspace.Paths,
            new DataStorageMigrationService(
                workspace.Paths,
                workspace.Repository,
                new StorageLocationStore(
                    Path.Combine(workspace.Root, "storage-location.json"))),
            new AutoHideSettingsStore(workspace.DrawerService));
    }

    private static Task RunOnStaAsync(Func<Task> test)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await test(); finished.SetResult(); }
                catch (Exception exception) { finished.SetException(exception); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task.WaitAsync(TimeSpan.FromSeconds(120));
    }

    private sealed class TodoWorkspace : IDisposable
    {
        private TodoWorkspace(
            string root,
            AppPaths paths,
            DrawerRepository repository,
            DrawerService drawerService,
            TodoService todoService,
            Box todoBox)
        {
            Root = root;
            Paths = paths;
            Repository = repository;
            DrawerService = drawerService;
            TodoService = todoService;
            TodoBox = todoBox;
        }

        public string Root { get; }

        public AppPaths Paths { get; }

        public DrawerRepository Repository { get; }

        public DrawerService DrawerService { get; }

        public TodoService TodoService { get; }

        public Box TodoBox { get; }

        public static async Task<TodoWorkspace> CreateAsync()
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                "WitchDrawer.TodoDetailTests",
                Guid.NewGuid().ToString("N"));
            var paths = new AppPaths(root);
            var repository = new DrawerRepository(paths.DatabasePath);
            var drawerService = new DrawerService(paths, repository);
            await drawerService.InitializeAsync();
            var todoBox = await drawerService.CreateBoxAsync(
                "待办收纳盒",
                BoxType.Todo);

            return new TodoWorkspace(
                root,
                paths,
                repository,
                drawerService,
                new TodoService(repository),
                todoBox);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
                // Temp cleanup should not hide the test result.
            }
        }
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

    private sealed class NoOpFileLauncher : IFileLauncher
    {
        public Task OpenAsync(
            string path,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
