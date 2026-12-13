using CommunityToolkit.Mvvm.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.Localization;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Services;

namespace WitchDrawer.App.ViewModels;

public sealed record ArchiveRow(ArchivedTodoItemViewModel Item, string? Heading);

public sealed class ArchiveViewModel : LocalizedObservableObject
{
    private readonly DrawerService _drawerService;
    private readonly TodoService _todoService;
    private readonly IAppLogger _logger;
    private readonly UiOperationState _operations;
    private string StatusText { set => _operations.StatusText = value; }
    private const int BackgroundThreshold = 256;
    private int _loadVersion;
    private CancellationTokenSource? _filter;
    private Guid? _sourceId;
    private string _query = string.Empty;
    private IReadOnlyList<ArchivedTodoItemViewModel> _items = [];
    private IReadOnlyList<ArchiveRow> _rows = [];

    public IReadOnlyList<ArchiveRow> Rows => _rows;
    public IReadOnlyDictionary<Guid, string> Sources { get; private set; } = new Dictionary<Guid, string>();
    public string SourceLabel => SourceId is Guid id && Sources.TryGetValue(id, out var name)
        ? name : Strings.Get("ArchiveAllSources");

    public Guid? SourceId
    {
        get => _sourceId;
        set
        {
            if (!SetProperty(ref _sourceId, value)) return;
            OnPropertyChanged(nameof(SourceLabel));
            RefreshRows();
        }
    }

    public string Query
    {
        get => _query;
        set { if (SetProperty(ref _query, value)) RefreshRows(); }
    }

    public bool HasArchive => _items.Count > 0;

    protected override void OnLanguageChanged() => RefreshRows();

    // The repository orders newest first. Mark the first visible row of each
    // local day after filtering so a single recycling list can render the history.
    private void RefreshRows() =>
        FireAndForget.Run(RefreshRowsAsync(), _logger, "Failed to filter archived tasks.");

    private async Task RefreshRowsAsync()
    {
        _filter?.Cancel();
        using var filter = _filter = new CancellationTokenSource();
        var items = _items;
        var source = SourceId;
        var query = Query.Trim();
        var today = DateTime.Today;
        var token = filter.Token;
        try
        {
            var rows = items.Count < BackgroundThreshold
                ? BuildRows()
                : await Task.Run(BuildRows, token);
            if (token.IsCancellationRequested) return;
            _rows = rows;
            OnPropertyChanged(nameof(Rows));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_filter, filter)) _filter = null;
        }

        List<ArchiveRow> BuildRows()
        {
            DateTime? previous = null;
            var rows = new List<ArchiveRow>();
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (source is Guid id && item.Model.BoxId != id) continue;
                if (!item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)) continue;
                var day = item.LocalTime.Date;
                rows.Add(new ArchiveRow(item, day == previous ? null : DayLabel(day, today)));
                previous = day;
            }
            return rows;
        }
    }

    internal static string DayLabel(DateTime day, DateTime today)
    {
        if (day == today) return Strings.Get("ArchiveToday");
        if (day == today.AddDays(-1)) return Strings.Get("ArchiveYesterday");
        return day.ToString(day.Year == today.Year ? "M" : "D", Strings.Culture);
    }

    private async Task SetItemsAsync(int version, Func<IReadOnlyList<ArchivedTodoItemViewModel>> createItems)
    {
        var snapshot = await Task.Run(() =>
        {
            var items = createItems();
            var sources = items.DistinctBy(item => item.Model.BoxId)
                .ToDictionary(item => item.Model.BoxId, item => item.BoxName);
            return (items, sources);
        });
        if (version != _loadVersion) return;
        _items = snapshot.items;
        Sources = snapshot.sources;
        if (_sourceId is Guid id && !Sources.ContainsKey(id))
        {
            _sourceId = null;
            OnPropertyChanged(nameof(SourceId));
        }
        OnPropertyChanged(nameof(Sources));
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(HasArchive));
        await RefreshRowsAsync();
    }

    public TodoUndoViewModel ArchiveUndo { get; } = new();
    public IAsyncRelayCommand RestoreArchivedTodoCommand { get; }
    public IAsyncRelayCommand DeleteArchivedTodoCommand { get; }
    public IAsyncRelayCommand UndoArchivedDeleteCommand { get; }

    public ArchiveViewModel(DrawerService drawer, TodoService todo, IAppLogger logger, UiOperationState operations)
    {
        _drawerService = drawer;
        _todoService = todo;
        _logger = logger;
        _operations = operations;
        RestoreArchivedTodoCommand = new AsyncRelayCommand<ArchivedTodoItemViewModel?>(RestoreArchivedTodoAsync);
        DeleteArchivedTodoCommand = new AsyncRelayCommand<ArchivedTodoItemViewModel?>(DeleteArchivedTodoAsync);
        UndoArchivedDeleteCommand = new AsyncRelayCommand(UndoArchivedDeleteAsync, () => !operations.IsBusy && ArchiveUndo.IsAvailable);
        ArchiveUndo.AvailabilityChanged += (_, _) => UndoArchivedDeleteCommand.NotifyCanExecuteChanged();
        operations.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UiOperationState.IsBusy)) UndoArchivedDeleteCommand.NotifyCanExecuteChanged();
        };
    }

    private async Task RestoreArchivedTodoAsync(ArchivedTodoItemViewModel? todo)
    {
        if (todo is null)
        {
            return;
        }

        await _operations.RunAsync(async () =>
        {
            await _todoService.RestoreArchivedAsync(todo.Id);
            await LoadAsync();
            StatusText = Strings.Format("ArchiveRestoredCompleted", todo.Title, todo.BoxName);
        });
    }

    private async Task DeleteArchivedTodoAsync(ArchivedTodoItemViewModel? todo)
    {
        if (todo is null)
        {
            return;
        }

        await _operations.RunAsync(async () =>
        {
            var undo = await _todoService.DeleteWithUndoAsync(todo.Id, expectedArchived: true);
            var items = _items;
            await SetItemsAsync(++_loadVersion, () => items.Where(item => item.Id != todo.Id).ToArray());
            ArchiveUndo.Offer(undo);
            StatusText = Strings.Format("DeletedArchivedTaskUndoWithin10Seconds", todo.Title);
        });
    }

    private Task UndoArchivedDeleteAsync()
    {
        var pending = ArchiveUndo.Pending;
        if (pending is null) return Task.CompletedTask;
        return _operations.RunAsync(async () =>
        {
            await _todoService.UndoDeleteAsync(pending.Token);
            ArchiveUndo.Clear();
            await LoadAsync();
            StatusText = Strings.Get("UndidArchivedTaskDeletion");
        });
    }

    public async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var archivedTodos = await _todoService.GetArchivedTodosAsync();
            var boxes = await _drawerService.GetBoxesAsync();
            if (version != _loadVersion) return;
            var boxNames = boxes.ToDictionary(box => box.Id, box => box.Name);
            var fallback = Strings.Get("TaskBox");
            await SetItemsAsync(version, () => archivedTodos.Select(todo => new ArchivedTodoItemViewModel(
                todo, boxNames.GetValueOrDefault(todo.BoxId, fallback))).ToArray());
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to load archived todos.");
            if (version == _loadVersion) StatusText = exception.Message;
        }
    }

}
