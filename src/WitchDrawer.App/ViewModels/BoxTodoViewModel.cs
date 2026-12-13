using System.Collections.ObjectModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;

namespace WitchDrawer.App.ViewModels;

internal sealed class BoxTodoViewModel : ObservableObject, ITodoOrdering
{
    private readonly TodoService _todoService;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _todoViewGate = new(1, 1);
    private string _newTodoTitle = string.Empty;
    private Guid BoxId { get; }
    internal bool IsTodoBox { get; set; }
    public bool IsBusy { get; private set; }
    internal event Action<bool>? BusyChanged;
    internal event Action<string>? StatusChanged;

    internal BoxTodoViewModel(Guid boxId, bool isTodoBox, TodoService service, IAppLogger logger)
    {
        BoxId = boxId;
        IsTodoBox = isTodoBox;
        _todoService = service;
        _logger = logger;
        AddTodoCommand = new AsyncRelayCommand(AddTodoAsync, CanAddTodo);
        ToggleTodoCommand = new AsyncRelayCommand<TodoItemViewModel?>(ToggleTodoAsync, CanMutateTodo);
        ArchiveCompletedTodosCommand = new AsyncRelayCommand(ArchiveCompletedTodosAsync, CanArchiveCompletedTodos);
        DeleteTodoCommand = new AsyncRelayCommand<TodoItemViewModel?>(DeleteTodoAsync, CanMutateTodo);
        SaveTodoCommand = new AsyncRelayCommand<TodoItemViewModel?>(SaveTodoAsync, CanMutateTodo);
        UndoDeleteCommand = new AsyncRelayCommand(UndoDeleteAsync, () => !IsBusy && Undo.IsAvailable);
        Undo.AvailabilityChanged += (_, _) => UndoDeleteCommand.NotifyCanExecuteChanged();
    }

    public ObservableCollection<TodoItemViewModel> TodoItems { get; } = [];
    public IAsyncRelayCommand AddTodoCommand { get; }

    public IAsyncRelayCommand<TodoItemViewModel?> ToggleTodoCommand { get; }

    public IAsyncRelayCommand ArchiveCompletedTodosCommand { get; }

    public IAsyncRelayCommand<TodoItemViewModel?> DeleteTodoCommand { get; }

    public IAsyncRelayCommand<TodoItemViewModel?> SaveTodoCommand { get; }
    public IAsyncRelayCommand UndoDeleteCommand { get; }
    public TodoUndoViewModel Undo { get; } = new();
    public bool HasTodos => TodoItems.Count > 0;

    public string NewTodoTitle
    {
        get => _newTodoTitle;
        set
        {
            if (SetProperty(ref _newTodoTitle, value))
            {
                AddTodoCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public int TodoRemainingCount => TodoItems.Count(todo => !todo.IsCompleted);

    public int TodoCompletedCount => TodoItems.Count(todo => todo.IsCompleted);

    private TodoSortMode _sortMode;

    public TodoSortMode SortMode
    {
        get => _sortMode;
        private set
        {
            if (SetProperty(ref _sortMode, value)) OnPropertyChanged(nameof(IsManualOrder));
        }
    }
    public bool IsManualOrder => SortMode == TodoSortMode.Manual;

    public Task SetSortModeAsync(TodoSortMode mode) => RunTodoOperationAsync(async () =>
    {
        await _todoService.SetSortModeAsync(BoxId, mode);
        SortMode = mode;
        ApplyTodoItems(TodoItems.Select(item => item.Model));
        return Strings.Get("TodoOrderSaved");
    });

    public Task MoveTodoAsync(TodoItemViewModel source, TodoItemViewModel target, bool after)
    {
        if (!IsManualOrder || !CanMutateTodo(source) || !CanMutateTodo(target) ||
            source.IsCompleted != target.IsCompleted) return Task.CompletedTask;

        return RunTodoOperationAsync(async () =>
        {
            await _todoService.MoveTodoAsync(BoxId, source.Id, target.Id, source.IsCompleted, after);
            ApplyTodoItems(await _todoService.GetTodosAsync(BoxId));
            return Strings.Get("TodoOrderSaved");
        });
    }

    private ListCollectionView? _pendingTodos;

    public ListCollectionView PendingTodos
    {
        get
        {
            if (_pendingTodos is null)
            {
                _pendingTodos = new ListCollectionView(TodoItems)
                {
                    Filter = item => item is TodoItemViewModel { IsCompleted: false }
                };
                _pendingTodos.LiveFilteringProperties.Add(nameof(TodoItemViewModel.IsCompleted));
                _pendingTodos.IsLiveFiltering = true;
            }
            return _pendingTodos;
        }
    }

    private bool CanAddTodo()
    {
        return IsTodoBox && !IsBusy && NewTodoTitle.Trim().Length is > 0 and <= TodoService.MaximumTitleLength;
    }

    private Task AddTodoAsync() => RunTodoOperationAsync(async () =>
    {
        var title = NewTodoTitle;
        var item = await _todoService.AddTodoAsync(BoxId, title);
        UpsertTodo(item);
        if (NewTodoTitle == title) NewTodoTitle = string.Empty;
        return Strings.Get("Added");
    });

    private Task ToggleTodoAsync(TodoItemViewModel? todo)
    {
        if (todo is null || !IsTodoBox)
        {
            return Task.CompletedTask;
        }

        var completed = !todo.IsCompleted;
        return RunTodoOperationAsync(async () =>
        {
            UpsertTodo(await _todoService.SetCompletedAsync(todo.Id, completed));
            return completed ? Strings.Get("Completed") : Strings.Get("Restored");
        });
    }

    private bool CanMutateTodo(TodoItemViewModel? todo) =>
        IsTodoBox && !IsBusy && todo is not null && todo.Model.BoxId == BoxId && TodoItems.Contains(todo);

    private Task SaveTodoAsync(TodoItemViewModel? todo)
    {
        if (!CanMutateTodo(todo) || !todo!.IsEditing) return Task.CompletedTask;
        var title = todo.EditTitle; var expected = todo.OriginalEditTitle;
        return RunTodoOperationAsync(async () =>
        {
            var updated = await _todoService.UpdateTitleAsync(todo.Id, title, expected);
            UpsertTodo(updated); todo.CancelEdit(); return Strings.Get("TaskSaved");
        });
    }

    private bool CanArchiveCompletedTodos()
    {
        return IsTodoBox && !IsBusy && TodoCompletedCount > 0;
    }

    private Task ArchiveCompletedTodosAsync() => RunTodoOperationAsync(async () =>
    {
        var archivedCount = await _todoService.ArchiveCompletedAsync(BoxId);
        ApplyTodoItems(await _todoService.GetTodosAsync(BoxId));
        return archivedCount == 0 ? Strings.Get("NoTasksToArchive") : Strings.Format("ArchivedItems", archivedCount);
    });

    private Task DeleteTodoAsync(TodoItemViewModel? todo)
    {
        if (todo is null || !IsTodoBox)
        {
            return Task.CompletedTask;
        }

        return RunTodoOperationAsync(async () =>
        {
            var undo = await _todoService.DeleteWithUndoAsync(todo.Id, expectedArchived: false);
            TodoItems.Remove(todo); NotifyTodoState(); Undo.Offer(undo);
            return Strings.Get("DeletedUndoWithin10Seconds");
        });
    }

    private Task UndoDeleteAsync()
    {
        var pending = Undo.Pending;
        if (pending is null || pending.BoxId != BoxId) return Task.CompletedTask;
        return RunTodoOperationAsync(async () =>
        {
            UpsertTodo(await _todoService.UndoDeleteAsync(pending.Token)); Undo.Clear(); return Strings.Get("DeletionUndone");
        });
    }

    private async Task RunTodoOperationAsync(Func<Task<string>> operation)
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            IsBusy = true;
            BusyChanged?.Invoke(true);
            NotifyTodoCommands();
            await _todoViewGate.WaitAsync();
            try
            {
                var message = await operation();
                StatusChanged?.Invoke(message);
            }
            finally { _todoViewGate.Release(); }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to update todo box.");
            StatusChanged?.Invoke(exception.Message);
        }
        finally
        {
            IsBusy = false;
            BusyChanged?.Invoke(false);
            NotifyTodoCommands();
        }
    }

    internal async Task LoadAsync()
    {
        await _todoViewGate.WaitAsync();
        try
        {
            var list = await _todoService.GetListAsync(BoxId);
            SortMode = list.SortMode;
            ApplyTodoItems(list.Items);
            if (!IsBusy && !Undo.IsAvailable)
                StatusChanged?.Invoke(string.Empty);
        }
        finally
        {
            _todoViewGate.Release();
        }
    }

    private void UpsertTodo(TodoItem model) => ApplyTodoItems(TodoItems.Select(item => item.Model).Where(item => item.Id != model.Id).Append(model));
    private void ApplyTodoItems(IEnumerable<TodoItem> items)
    {
        TodoCollectionSync.Apply(TodoItems, TodoCollectionSync.Ordered(items.Where(item => !item.IsArchived), SortMode));
        NotifyTodoState();
    }
    private void NotifyTodoState()
    {
        OnPropertyChanged(nameof(TodoRemainingCount));
        OnPropertyChanged(nameof(TodoCompletedCount));
        OnPropertyChanged(nameof(HasTodos));
        NotifyTodoCommands();
    }

    private void NotifyTodoCommands()
    {
        AddTodoCommand.NotifyCanExecuteChanged();
        ToggleTodoCommand.NotifyCanExecuteChanged();
        DeleteTodoCommand.NotifyCanExecuteChanged();
        SaveTodoCommand.NotifyCanExecuteChanged();
        ArchiveCompletedTodosCommand.NotifyCanExecuteChanged();
        UndoDeleteCommand.NotifyCanExecuteChanged();
    }
}
