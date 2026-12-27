using System.IO;
using System.Windows.Controls;
using System.Windows.Data;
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

public sealed class BoxListOperationTests
{
    [Fact]
    public Task SilentStart_RegistersHotKeyWithoutCreatingTheControlCenter() => RunAsync((viewModel, drawer, logger) =>
    {
        var window = new MainWindow(viewModel, () => throw new InvalidOperationException(),
            logger, new QuickPanelHotKeySettingsStore(drawer.Settings), silentStart: true);
        try
        {
            window.InitializeMessageSource(QuickPanelHotKey.Default);
            Assert.Null(window.Content);
            Assert.DoesNotContain(logger.Errors, error => error is NullReferenceException);
            return Task.CompletedTask;
        }
        finally
        {
            window.ForceClose();
        }
    });

    [Fact]
    public Task ReorderBoxAsync_KeepsTheSidebarSelection() => RunAsync(async (viewModel, drawer, _) =>
    {
        while (viewModel.Boxes.Count < 3) await viewModel.CreateDrawerBoxCommand.ExecuteAsync(null);
        var sidebar = new ListBox { ItemsSource = viewModel.Boxes };
        sidebar.SetBinding(ListBox.SelectedItemProperty,
            new Binding(nameof(MainViewModel.SelectedBox)) { Source = viewModel, Mode = BindingMode.TwoWay });
        var ids = viewModel.Boxes.Select(box => box.Id).ToArray();
        var selected = viewModel.Boxes[1];
        viewModel.SelectedBox = selected;
        await viewModel.WaitForPendingLoadsAsync();
        var changes = 0;
        viewModel.Boxes.CollectionChanged += (_, _) => changes++;

        // Both drops leave the box where it already is.
        await viewModel.ReorderBoxAsync(ids[1], ids[0], insertAfter: true);
        await viewModel.ReorderBoxAsync(ids[1], ids[2], insertAfter: false);

        Assert.Equal(0, changes);
        Assert.Same(selected, viewModel.SelectedBox);

        await viewModel.ReorderBoxAsync(ids[1], ids[2], insertAfter: true);
        Assert.Equal([ids[0], ids[2], ids[1]], viewModel.Boxes.Take(3).Select(box => box.Id));
        await viewModel.ReorderBoxAsync(ids[1], ids[0], insertAfter: false);

        var expected = new[] { ids[1], ids[0] }.Concat(ids.Skip(2)).ToArray();
        Assert.Equal(expected, viewModel.Boxes.Select(box => box.Id));
        Assert.Equal(expected, (await drawer.GetBoxesAsync()).Select(box => box.Id));
        Assert.Same(selected, viewModel.SelectedBox);
        Assert.Same(selected, sidebar.SelectedItem);
    });

    [Fact]
    public Task SortModeCommand_ReportsAFailedSaveInsteadOfThrowing() => RunAsync(async (viewModel, _, logger) =>
    {
        var box = new BoxViewModel(viewModel.Boxes.First(candidate => candidate.SupportsSorting).Model,
            new FailingSettings(), BoxVisualStyle.Modern, isPositionLocked: false);
        viewModel.SelectedBox = box;
        await viewModel.WaitForPendingLoadsAsync();
        logger.Errors.Clear();

        await viewModel.SetSelectedBoxSortModeCommand.ExecuteAsync(DrawerItemSortMode.Name);

        Assert.Equal(DrawerItemSortMode.Free, box.DrawerItemSortMode);
        Assert.Equal("settings are read-only", viewModel.StatusText);
        Assert.Equal("settings are read-only", Assert.Single(logger.Errors).Message);
    });

    [Fact]
    public Task DeletingABoxWithUnregisteredFiles_TellsTheUserWhereTheyAre() => RunAsync(async (viewModel, _, _) =>
    {
        var messages = new List<string>();
        viewModel.LeftoverFilesFound += (_, message) =>
        {
            Assert.False(viewModel.IsBusy);
            messages.Add(message);
        };
        await viewModel.CreateDrawerBoxCommand.ExecuteAsync(null);
        await viewModel.DeleteSelectedBoxCommand.ExecuteAsync(null);
        Assert.Empty(messages);

        await viewModel.CreateDrawerBoxCommand.ExecuteAsync(null);
        var directory = viewModel.SelectedBox!.Model.StoragePath!;
        File.WriteAllText(Path.Combine(directory, "stray.txt"), "not registered");
        await viewModel.DeleteSelectedBoxCommand.ExecuteAsync(null);

        Assert.Contains(Path.GetFullPath(directory), Assert.Single(messages));
        Assert.True(File.Exists(Path.Combine(directory, "stray.txt")));
    });

    [Fact]
    public async Task RecordCrash_WritesTheExceptionBeforeTheProcessEnds()
    {
        var root = Path.Combine(Path.GetTempPath(), "WitchDrawerTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var logger = new FileAppLogger(root);

            UnhandledExceptionLogging.RecordCrash(logger, new IOException("disk went away"));

            var text = File.ReadAllText(Assert.Single(Directory.GetFiles(root, "*.log")));
            Assert.Contains("Unhandled exception", text);
            Assert.Contains("System.IO.IOException: disk went away", text);
        }
        finally
        {
            await TestDirectoryCleanup.DeleteAsync(root);
        }
    }

    private static Task RunAsync(Func<MainViewModel, DrawerService, RecordingLogger, Task> test)
    {
        var finished = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await RunWithViewModelAsync(test); finished.SetResult(); }
                catch (Exception exception) { finished.SetException(exception); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task RunWithViewModelAsync(Func<MainViewModel, DrawerService, RecordingLogger, Task> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "WitchDrawerTests", Guid.NewGuid().ToString("N"));
        MainViewModel? viewModel = null;
        try
        {
            var paths = new AppPaths(root);
            var repository = new DrawerRepository(paths.DatabasePath);
            var drawer = new DrawerService(paths, repository);
            await drawer.InitializeAsync();
            var logger = new RecordingLogger();
            var launcher = new NoOpLauncher();
            var styles = new BoxVisualStyleStore(drawer, logger);
            viewModel = MainViewModelFactory.Create(drawer, new TodoService(repository), launcher,
                new WitchDrawer.Native.Files.ShellChangeNotifierService(), logger,
                new QuickPanelViewModel(drawer, launcher, logger, styles), new UpdateService(logger), styles,
                new BoxPositionLockStateStore(drawer, logger), paths,
                new DataStorageMigrationService(paths, repository,
                    new StorageLocationStore(Path.Combine(root, "storage-location.json"))),
                new AutoHideSettingsStore(drawer));
            await viewModel.LoadAsync();
            await test(viewModel, drawer, logger);
        }
        finally
        {
            if (viewModel is not null) await viewModel.WaitForPendingLoadsAsync();
            await TestDirectoryCleanup.DeleteAsync(root);
        }
    }

    private sealed class NoOpLauncher : IFileLauncher
    {
        public Task OpenAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingLogger : IAppLogger
    {
        public List<Exception> Errors { get; } = [];
        public void Info(string message) { }
        public void Error(Exception exception, string message) => Errors.Add(exception);
    }

    private sealed class FailingSettings : ISettingsStore
    {
        public Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
        public Task<IReadOnlyDictionary<string, string>> GetAllSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        public Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default) =>
            Task.FromException(new IOException("settings are read-only"));
        public Task<bool> DeleteSettingAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }
}
