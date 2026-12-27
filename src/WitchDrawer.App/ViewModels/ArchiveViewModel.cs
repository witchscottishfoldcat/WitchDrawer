using CommunityToolkit.Mvvm.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.Localization;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Services;

namespace WitchDrawer.App.ViewModels;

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
    private ArchivePeriod _period;

    public ArchiveResults Results { get; private set; } =
        ArchiveResults.Build([], null, "", default, DateTime.Today, CancellationToken.None);
    public IReadOnlyList<ArchiveRow> Rows => Results.Rows;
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
    public bool HasFilters => HasDateOrSourceFilter || Query.Length > 0;
    public bool HasDateOrSourceFilter => _period.Year != 0 || SourceId.HasValue;
    public string FilterLabel
    {
        get
        {
            if (_period.Year == 0) return SourceId.HasValue ? SourceLabel : Strings.Get("ArchiveFilters");
            var date = _period.Day != 0 ? $"{_period.Year:D4}/{_period.Month:D2}/{_period.Day:D2}"
                : _period.Month != 0 ? $"{_period.Year:D4}/{_period.Month:D2}" : Strings.Format("ArchiveYear", _period.Year);
            return SourceId.HasValue ? $"{date} · {SourceLabel}" : date;
        }
    }
    public bool CanSelectMonth => _period.Year != 0;
    public bool CanSelectDay => _period.Month != 0;
    public IRelayCommand ClearFiltersCommand { get; }

    public ArchiveDateOption? Year
    {
        get => Results.Years.FirstOrDefault(option => option.Value == _period.Year);
        set
        {
            if (value is null || value.Value == _period.Year) return;
            _period = new ArchivePeriod(value.Value);
            RefreshRows();
        }
    }

    public ArchiveDateOption? Month
    {
        get => Results.Months.FirstOrDefault(option => option.Value == _period.Month);
        set
        {
            if (!CanSelectMonth || value is null || value.Value == _period.Month) return;
            _period = new ArchivePeriod(_period.Year, value.Value);
            RefreshRows();
        }
    }

    public ArchiveDateOption? Day
    {
        get => Results.Days.FirstOrDefault(option => option.Value == _period.Day);
        set
        {
            if (!CanSelectDay || value is null || value.Value == _period.Day) return;
            _period = _period with { Day = value.Value };
            RefreshRows();
        }
    }

    private void ClearFilters()
    {
        _period = default;
        _sourceId = null;
        _query = string.Empty;
        OnPropertyChanged(nameof(SourceId));
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(Query));
        RefreshRows();
    }

    protected override void OnLanguageChanged() => RefreshRows();

    private void RefreshRows() =>
        FireAndForget.Run(RefreshRowsAsync(), _logger, "Failed to filter archived tasks.");

    private async Task RefreshRowsAsync()
    {
        _filter?.Cancel();
        using var filter = _filter = new CancellationTokenSource();
        var items = _items;
        var source = SourceId;
        var query = Query.Trim();
        var period = _period;
        var today = DateTime.Today;
        var token = filter.Token;
        try
        {
            OnPropertyChanged(nameof(HasFilters));
            OnPropertyChanged(nameof(HasDateOrSourceFilter));
            OnPropertyChanged(nameof(FilterLabel));
            ArchiveResults Build() => ArchiveResults.Build(items, source, query, period, today, token);
            var results = items.Count < BackgroundThreshold ? Build() : await Task.Run(Build, token);
            if (token.IsCancellationRequested) return;
            Results = results;
            OnPropertyChanged(nameof(Results));
            OnPropertyChanged(nameof(Rows));
            OnPropertyChanged(nameof(Year));
            OnPropertyChanged(nameof(Month));
            OnPropertyChanged(nameof(Day));
            OnPropertyChanged(nameof(CanSelectMonth));
            OnPropertyChanged(nameof(CanSelectDay));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_filter, filter)) _filter = null;
        }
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
        ClearFiltersCommand = new RelayCommand(ClearFilters);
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
            await SetItemsAsync(version, () =>
            {
                var items = archivedTodos.Select(todo => new ArchivedTodoItemViewModel(
                    todo, boxNames.GetValueOrDefault(todo.BoxId, fallback))).ToArray();
                // SQLite puts null archive dates last. Merge legacy rows by their effective timestamp.
                return items.Length > 0 && items[^1].Model.ArchivedAt is null
                    ? items.OrderByDescending(item => item.LocalTime).ToArray()
                    : items;
            });
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to load archived todos.");
            if (version == _loadVersion) StatusText = exception.Message;
        }
    }

}
