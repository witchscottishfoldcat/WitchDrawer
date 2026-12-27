using WitchDrawer.App.Localization;
using WitchDrawer.Core.Localization;
using System.Collections.ObjectModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;

namespace WitchDrawer.App.ViewModels;

public sealed class TodoBoxDetailViewModel : LocalizedObservableObject, ITodoOrdering
{
    protected override void OnLanguageChanged()
    {
        if (!IsBusy) StatusText = string.Empty;
    }

    private readonly TodoService _todoService;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _loadCts;
    private int _loadVersion;
    private int _selectionVersion;
    private Guid? _boxId;
    private string _newTodoTitle = string.Empty;
    private string _statusText = string.Empty;
    private bool _completedExpanded = true;
    private bool _isBusy;
    private int _busyOperationCount;

    public TodoBoxDetailViewModel(TodoService todoService, IAppLogger logger)
    {
        _todoService = todoService;
        _logger = logger;
        AddTodoCommand = new AsyncRelayCommand(AddTodoAsync, CanAddTodo);
        ToggleTodoCommand = new AsyncRelayCommand<TodoItemViewModel?>(ToggleTodoAsync, CanMutateTodo);
        DeleteTodoCommand = new AsyncRelayCommand<TodoItemViewModel?>(DeleteTodoAsync, CanMutateTodo);
        SaveTodoCommand = new AsyncRelayCommand<TodoItemViewModel?>(SaveTodoAsync, CanMutateTodo);
        ArchiveCompletedCommand = new AsyncRelayCommand(ArchiveCompletedAsync, () => BoxId is not null && !IsBusy && HasCompletedTodos);
        UndoDeleteCommand = new AsyncRelayCommand(UndoDeleteAsync, () => !IsBusy && Undo.IsAvailable && Undo.Pending?.BoxId == BoxId);
        Undo.AvailabilityChanged += (_, _) => UndoDeleteCommand.NotifyCanExecuteChanged();
    }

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

    public Task SetSortModeAsync(TodoSortMode mode) => RunMutationAsync(async (boxId, current) =>
    {
        await _todoService.SetSortModeAsync(boxId, mode);
        if (current())
        {
            SortMode = mode;
            ApplyItems(AllModels());
        }
        return Strings.Get("TodoOrderSaved");
    });

    public Task MoveTodoAsync(TodoItemViewModel source, TodoItemViewModel target, bool after)
    {
        if (!IsManualOrder || !CanMutateTodo(source) || !CanMutateTodo(target) ||
            source.IsCompleted != target.IsCompleted) return Task.CompletedTask;

        return RunMutationAsync(async (boxId, current) =>
        {
            await _todoService.MoveTodoAsync(boxId, source.Id, target.Id, source.IsCompleted, after);
            var todos = await _todoService.GetTodosAsync(boxId);
            if (current()) ApplyItems(todos);
            return Strings.Get("TodoOrderSaved");
        });
    }

    public event EventHandler<BoxItemsChangedEventArgs>? ItemsChanged;
    public ObservableCollection<TodoItemViewModel> ActiveTodos { get; } = [];
    public ObservableCollection<TodoItemViewModel> CompletedTodos { get; } = [];
    public TodoUndoViewModel Undo { get; } = new();
    public IAsyncRelayCommand AddTodoCommand { get; }
    public IAsyncRelayCommand<TodoItemViewModel?> ToggleTodoCommand { get; }
    public IAsyncRelayCommand<TodoItemViewModel?> DeleteTodoCommand { get; }
    public IAsyncRelayCommand<TodoItemViewModel?> SaveTodoCommand { get; }
    public IAsyncRelayCommand ArchiveCompletedCommand { get; }
    public IAsyncRelayCommand UndoDeleteCommand { get; }
    public Guid? BoxId { get => _boxId; private set => SetProperty(ref _boxId, value); }
    public string NewTodoTitle { get => _newTodoTitle; set { if (SetProperty(ref _newTodoTitle, value)) AddTodoCommand.NotifyCanExecuteChanged(); } }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) NotifyCommands(); } }
    public bool CompletedExpanded
    {
        get => _completedExpanded;
        set
        {
            if (SetProperty(ref _completedExpanded, value))
                UpdateSections();
        }
    }

    public string Summary => IsEmpty ? Strings.Get("SeparateDesktopTaskList")
        : Strings.Format("TodoOverview", RemainingCount, CompletedCount);

    // One virtualized list keeps both sections on the same scroll surface. The
    // header is not a TodoItemViewModel, so a drag cannot cross the boundary.
    private CompositeCollection? _rows;
    public CompositeCollection Rows
    {
        get
        {
            if (_rows is null)
            {
                _rows = new CompositeCollection { new CollectionContainer { Collection = ActiveTodos } };
                UpdateSections();
            }
            return _rows;
        }
    }

    private void UpdateSections()
    {
        if (_rows is null) return;
        if (HasCompletedTodos && _rows.Count == 1) _rows.Add(this);
        if (HasCompletedTodos && CompletedExpanded)
        {
            if (_rows.Count == 2) _rows.Add(new CollectionContainer { Collection = CompletedTodos });
        }
        else
        {
            if (_rows.Count == 3) _rows.RemoveAt(2);
            if (!HasCompletedTodos && _rows.Count == 2) _rows.RemoveAt(1);
        }
    }

    public int RemainingCount => ActiveTodos.Count;
    public int CompletedCount => CompletedTodos.Count;
    public int TotalCount => RemainingCount + CompletedCount;
    public int CompletionPercentage => TotalCount == 0 ? 0 : (int)Math.Round(CompletedCount * 100d / TotalCount, MidpointRounding.AwayFromZero);
    public bool IsEmpty => TotalCount == 0;
    public bool HasActiveTodos => RemainingCount > 0;
    public bool HasCompletedTodos => CompletedCount > 0;

    public async Task LoadAsync(Guid? boxId)
    {
        _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token; var version = ++_loadVersion;
        if (BoxId != boxId)
        {
            _selectionVersion++;
            BoxId = boxId;
            SortMode = TodoSortMode.Manual;
            CompletedExpanded = true;
            NewTodoTitle = string.Empty;
            Undo.Clear();
            ApplyItems([]);
        }
        if (boxId is null) { StatusText = Strings.Get("SelectATaskBox"); return; }
        BeginBusy();
        var entered = false;
        try
        {
            await _gate.WaitAsync(token);
            entered = true;
            var list = await _todoService.GetListAsync(boxId.Value, token);
            if (version != _loadVersion || token.IsCancellationRequested) return;
            SortMode = list.SortMode;
            ApplyItems(list.Items);
            StatusText = string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { _logger.Error(exception, "Failed to load todo box."); if (version == _loadVersion) StatusText = exception.Message; }
        finally { if (entered) _gate.Release(); EndBusy(); }
    }

    private bool CanAddTodo() => BoxId is not null && !IsBusy && NewTodoTitle.Trim().Length is > 0 and <= TodoService.MaximumTitleLength;
    private bool CanMutateTodo(TodoItemViewModel? item) => !IsBusy && item is not null && item.Model.BoxId == BoxId && (ActiveTodos.Contains(item) || CompletedTodos.Contains(item));

    private Task AddTodoAsync() => RunMutationAsync(async (boxId, current) =>
    {
        var title = NewTodoTitle; var item = await _todoService.AddTodoAsync(boxId, title);
        if (current())
        {
            Upsert(item);
            if (NewTodoTitle == title) NewTodoTitle = string.Empty;
        }
        return Strings.Get("TaskAdded");
    });
    private Task ToggleTodoAsync(TodoItemViewModel? item)
    {
        if (!CanMutateTodo(item)) return Task.CompletedTask;
        var completed = !item!.IsCompleted;
        return RunMutationAsync(async (_, current) => { var updated = await _todoService.SetCompletedAsync(item.Id, completed); if (current()) Upsert(updated); return completed ? Strings.Get("TaskCompletedWellDone") : Strings.Get("TaskMarkedIncomplete"); });
    }
    private Task SaveTodoAsync(TodoItemViewModel? item)
    {
        if (!CanMutateTodo(item) || !item!.IsEditing) return Task.CompletedTask;
        var title = item.EditTitle; var expected = item.OriginalEditTitle;
        return RunMutationAsync(async (_, current) => { var updated = await _todoService.UpdateTitleAsync(item.Id, title, expected); if (current()) { Upsert(updated); item.CancelEdit(); } return Strings.Get("TaskSaved"); });
    }
    private Task DeleteTodoAsync(TodoItemViewModel? item)
    {
        if (!CanMutateTodo(item)) return Task.CompletedTask;
        return RunMutationAsync(async (_, current) => { var undo = await _todoService.DeleteWithUndoAsync(item!.Id, expectedArchived: false); if (current()) { ApplyItems(AllModels().Where(x => x.Id != item.Id)); Undo.Offer(undo); } return Strings.Get("TaskDeletedUndoWithin10Seconds"); });
    }
    private Task UndoDeleteAsync()
    {
        var pending = Undo.Pending; if (pending is null || pending.BoxId != BoxId) return Task.CompletedTask;
        return RunMutationAsync(async (_, current) => { var restored = await _todoService.UndoDeleteAsync(pending.Token); if (current()) { Upsert(restored); Undo.Clear(); } return Strings.Get("DeletionUndone"); });
    }
    private Task ArchiveCompletedAsync() => RunMutationAsync(async (boxId, current) => { var count = await _todoService.ArchiveCompletedAsync(boxId); var todos = await _todoService.GetTodosAsync(boxId); if (current()) ApplyItems(todos); return count == 0 ? Strings.Get("NoCompletedTasksToArchive") : Strings.Format("ArchivedItems", count); });

    private async Task RunMutationAsync(Func<Guid, Func<bool>, Task<string>> mutate)
    {
        if (IsBusy || BoxId is not Guid boxId) return;
        // A committed edit schedules its own reload before the service returns.
        // Only navigating away invalidates the mutation's UI updates.
        var selectionVersion = _selectionVersion;
        bool Current() => selectionVersion == _selectionVersion && BoxId == boxId;
        BeginBusy();
        var entered = false;
        try { await _gate.WaitAsync(); entered = true; var message = await mutate(boxId, Current); if (Current()) StatusText = message; ItemsChanged?.Invoke(this, new BoxItemsChangedEventArgs(boxId)); }
        catch (Exception exception) { _logger.Error(exception, "Failed to update todo box."); if (Current()) StatusText = exception.Message; }
        finally { if (entered) _gate.Release(); EndBusy(); }
    }

    private void BeginBusy()
    {
        _busyOperationCount++;
        IsBusy = true;
    }

    private void EndBusy()
    {
        if (_busyOperationCount > 0) _busyOperationCount--;
        IsBusy = _busyOperationCount > 0;
    }
    private IEnumerable<TodoItem> AllModels() => ActiveTodos.Concat(CompletedTodos).Select(item => item.Model);
    private void Upsert(TodoItem model) => ApplyItems(AllModels().Where(item => item.Id != model.Id).Append(model));
    private void ApplyItems(IEnumerable<TodoItem> items)
    {
        var models = TodoCollectionSync.Ordered(items, SortMode).ToArray();
        var existing = ActiveTodos.Concat(CompletedTodos).ToDictionary(item => item.Id);
        TodoCollectionSync.Apply(ActiveTodos, models.Where(item => !item.IsCompleted && !item.IsArchived), existing);
        TodoCollectionSync.Apply(CompletedTodos, models.Where(item => item.IsCompleted && !item.IsArchived), existing);
        UpdateSections();
        OnPropertyChanged(nameof(Summary));
        foreach (var name in new[] { nameof(RemainingCount), nameof(CompletedCount), nameof(TotalCount), nameof(CompletionPercentage), nameof(IsEmpty), nameof(HasActiveTodos), nameof(HasCompletedTodos) }) OnPropertyChanged(name);
        NotifyCommands();
    }
    private void NotifyCommands() { OnPropertyChanged(nameof(IsBusy)); AddTodoCommand.NotifyCanExecuteChanged(); ToggleTodoCommand.NotifyCanExecuteChanged(); DeleteTodoCommand.NotifyCanExecuteChanged(); SaveTodoCommand.NotifyCanExecuteChanged(); ArchiveCompletedCommand.NotifyCanExecuteChanged(); UndoDeleteCommand.NotifyCanExecuteChanged(); }
}
