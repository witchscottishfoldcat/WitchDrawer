using WitchDrawer.App.Localization;
using WitchDrawer.Core.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;

namespace WitchDrawer.App.ViewModels;

public sealed class QuickPanelViewModel : LocalizedObservableObject, IBoxContentRefreshTarget
{
    private const double ItemIconSizeDip = 30;

    private readonly DrawerService _drawerService;
    private readonly IFileLauncher _launcher;
    private readonly IAppLogger _logger;
    private readonly BoxVisualStyleStore _boxVisualStyleStore;
    private readonly Func<Task<IReadOnlyList<DrawerItem>>>? _loadItemsOverride;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private const int PageSize = 300;
    private int _total;
    private bool IsPaged => _total > PageSize && _loadItemsOverride is null;
    private CancellationTokenSource? _searchCancellation;
    internal Task PendingSearch { get; private set; } = Task.CompletedTask;
    private bool _hidden;
    private BoxRefreshRequest? _hiddenChanges;
    private int _openingItem;
    private bool _hasLoaded;
    private bool _firstLoadInProgress;
    private bool _refreshPendingDuringFirstLoad;
    private List<DrawerItemViewModel> _allItems = [];
    private string _searchText = string.Empty;
    private double _iconDpiScaleX = 1;
    private double _iconDpiScaleY = 1;
    private string _statusText = Strings.Get("QuickPanel");

    public QuickPanelViewModel(
        DrawerService drawerService,
        IFileLauncher launcher,
        IAppLogger logger,
        BoxVisualStyleStore boxVisualStyleStore)
        : this(drawerService, launcher, logger, boxVisualStyleStore, null)
    {
    }

    internal QuickPanelViewModel(
        DrawerService drawerService,
        IFileLauncher launcher,
        IAppLogger logger,
        BoxVisualStyleStore boxVisualStyleStore,
        Func<Task<IReadOnlyList<DrawerItem>>>? loadItemsOverride)
    {
        _drawerService = drawerService;
        _launcher = launcher;
        _logger = logger;
        _boxVisualStyleStore = boxVisualStyleStore;
        _loadItemsOverride = loadItemsOverride;
        OpenItemCommand = new AsyncRelayCommand<DrawerItemViewModel?>(TryOpenItemAsync);
    }

    public ResettableObservableCollection<DrawerItemViewModel> Items { get; } = [];

    public IAsyncRelayCommand<DrawerItemViewModel?> OpenItemCommand { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                _searchCancellation?.Cancel();
                if (IsPaged)
                {
                    Items.Clear();
                    PendingSearch = SearchPageAsync();
                }
                else ApplyFilter();
            }
        }
    }

    private async Task SearchPageAsync()
    {
        using var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            await Task.Delay(32, token);
            await _refreshGate.WaitAsync(token);
            try { await LoadCoreAsync(token); }
            finally { _refreshGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_searchCancellation == cancellation) _searchCancellation = null;
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    protected override void OnLanguageChanged() => StatusText = _hasLoaded
        ? Strings.Format("Items3", Items.Count, _total)
        : Strings.Get("QuickPanel");

    public void UpdateIconDisplayMetrics(double dpiScaleX, double dpiScaleY)
    {
        _iconDpiScaleX = NormalizeDpiScale(dpiScaleX);
        _iconDpiScaleY = NormalizeDpiScale(dpiScaleY);

        foreach (var item in _allItems)
        {
            item.RequestIconSize(GetIconPixelSize(item.IsPixelated));
        }
    }

    /// <summary>
    /// 首次打开查询首屏。隐藏期间合并通知，重复打开时仅在有变更时刷新。
    /// 同时到达的加载请求经 _refreshGate 串行合并：后到的请求看到已加载后直接返回。
    /// 尚未开始首次加载时无需记录变更；加载期间的变更会触发一次补读。
    /// </summary>
    public async Task EnsureLoadedAsync()
    {
        _hidden = false;
        if (_hiddenChanges is { } changes)
        {
            _hiddenChanges = null;
            await RefreshContentAsync(changes);
        }
        if (_hasLoaded)
        {
            return;
        }

        await _refreshGate.WaitAsync();
        try
        {
            if (!_hasLoaded)
            {
                await LoadWithCatchUpAsync();
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>重新查询当前页，保持结果数上限。</summary>
    public async Task LoadAsync()
    {
        await _refreshGate.WaitAsync();
        try
        {
            await LoadWithCatchUpAsync();
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// 运行期间仅在首次加载后刷新当前页。
    /// 未初始化时跳过，避免快捷面板从未打开却提前全量扫描。
    /// </summary>
    public async Task RefreshContentAsync(BoxRefreshRequest request)
    {
        if (_hidden && _hasLoaded)
        {
            _hiddenChanges = _hiddenChanges?.Merge(request) ?? request;
            return;
        }
        if (request.PresentationOnly && !IsPaged) await RefreshPresentationAsync(request);
        else await RefreshAllAsync();
    }

    internal void OnHidden()
    {
        _hidden = true;
        if (_searchCancellation is not null)
        {
            _hiddenChanges = BoxRefreshRequest.All;
            _searchCancellation.Cancel();
        }
    }

    private async Task RefreshPresentationAsync(BoxRefreshRequest request)
    {
        if (!_hasLoaded)
        {
            _refreshPendingDuringFirstLoad |= _firstLoadInProgress;
            return;
        }

        await _refreshGate.WaitAsync();
        try
        {
            var boxes = await _drawerService.GetBoxesAsync();
            var presentations = new Dictionary<Guid, (string Name, bool Pixelated)>();
            foreach (var box in boxes.Where(box => request.Affects(box.Id)))
            {
                var style = await _boxVisualStyleStore.LoadAsync(box);
                presentations.Add(box.Id, (box.Name, style == BoxVisualStyle.Pixel));
            }

            foreach (var item in _allItems)
                if (presentations.TryGetValue(item.Model.BoxId, out var presentation))
                    item.UpdateBoxPresentation(presentation.Name, presentation.Pixelated,
                        GetIconPixelSize(presentation.Pixelated));
            ApplyFilter();
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to refresh quick panel presentation.");
            StatusText = exception.Message;
        }
        finally { _refreshGate.Release(); }
    }

    public async Task RefreshAllAsync()
    {
        if (!_hasLoaded)
        {
            _refreshPendingDuringFirstLoad |= _firstLoadInProgress;
            return;
        }

        await LoadAsync();
    }

    private async Task LoadWithCatchUpAsync()
    {
        var isFirstLoad = !_hasLoaded;
        if (isFirstLoad)
        {
            _firstLoadInProgress = true;
        }

        try
        {
            _hasLoaded = await LoadCoreAsync();
            if (isFirstLoad && _hasLoaded && _refreshPendingDuringFirstLoad)
            {
                // Refresh calls made while the first query was in flight were skipped.
                // Read again after marking loaded so later calls wait on _refreshGate.
                _refreshPendingDuringFirstLoad = false;
                _hasLoaded = await LoadCoreAsync();
            }
        }
        finally
        {
            if (isFirstLoad)
            {
                _firstLoadInProgress = false;
                _refreshPendingDuringFirstLoad = false;
            }
        }
    }

    private async Task<bool> LoadCoreAsync(CancellationToken token = default)
    {
        try
        {
            var boxes = await _drawerService.GetBoxesAsync(token);
            var boxesById = boxes.ToDictionary(box => box.Id);
            var boxStyles = await Task.WhenAll(
                boxes.Select(async box =>
                    (box.Id, Style: await _boxVisualStyleStore.LoadAsync(box, token))));
            var stylesByBoxId = boxStyles.ToDictionary(entry => entry.Id, entry => entry.Style);
            while (true)
            {
                var query = SearchText.Trim();
                IReadOnlyList<DrawerItem> items;
                int total;
                if (_loadItemsOverride is not null)
                {
                    items = await _loadItemsOverride();
                    total = items.Count;
                }
                else
                    (total, items) = await _drawerService.GetQuickPageAsync(query, PageSize, token);

                token.ThrowIfCancellationRequested();
                if (total > PageSize && query != SearchText.Trim()) continue;
                _total = total;
                _allItems = CreateItemViewModels(items, boxesById, stylesByBoxId);
                break;
            }
            ApplyFilter();
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to load quick panel.");
            StatusText = exception.Message;
            return false;
        }
    }

    public Task RefreshBoxAsync(Guid boxId) => RefreshContentAsync(new([boxId]));

    private int GetIconPixelSize(bool isPixelated)
    {
        return DpiAwareIconSize.Calculate(
            ItemIconSizeDip,
            ItemIconSizeDip,
            _iconDpiScaleX,
            _iconDpiScaleY,
            isPixelated);
    }

    private static double NormalizeDpiScale(double value)
    {
        return double.IsFinite(value) && value > 0 ? value : 1;
    }

    internal async Task<bool> TryOpenItemAsync(DrawerItemViewModel? item)
    {
        if (item is null || Interlocked.Exchange(ref _openingItem, 1) != 0)
        {
            return false;
        }

        try
        {
            await _drawerService.OpenItemAsync(item.Id, _launcher);
            StatusText = Strings.Format("Opened", item.DisplayName);
            return true;
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to open item from quick panel.");
            StatusText = exception.Message;
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _openingItem, 0);
        }
    }

    private void ApplyFilter()
    {
        var query = SearchText.Trim();
        var filtered = string.IsNullOrWhiteSpace(query)
            ? _allItems
            : _allItems.Where(item =>
                item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.PathLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.BoxName.Contains(query, StringComparison.OrdinalIgnoreCase));

        Items.ReplaceAll(filtered.Take(PageSize));
        StatusText = Strings.Format("Items3", Items.Count, _total);
    }

    private List<DrawerItemViewModel> CreateItemViewModels(
        IEnumerable<DrawerItem> items,
        IReadOnlyDictionary<Guid, Box> boxesById,
        IReadOnlyDictionary<Guid, BoxVisualStyle> stylesByBoxId)
    {
        var existing = _allItems.ToDictionary(item => item.Id);
        return items
            .Select(item =>
            {
                boxesById.TryGetValue(item.BoxId, out var box);
                var isPixelated = stylesByBoxId.TryGetValue(
                    item.BoxId,
                    out var visualStyle)
                    && visualStyle == BoxVisualStyle.Pixel;
                if (existing.TryGetValue(item.Id, out var current) && current.Model == item)
                {
                    current.UpdateBoxPresentation(box?.Name ?? string.Empty, isPixelated, GetIconPixelSize(isPixelated));
                    return current;
                }
                return new DrawerItemViewModel(
                    item,
                    box?.Name ?? string.Empty,
                    isPixelated,
                    GetIconPixelSize(isPixelated),
                    _logger);
            })
            .ToList();
    }
}
