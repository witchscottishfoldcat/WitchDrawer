using WitchDrawer.Core.Localization;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Models;

namespace WitchDrawer.App.ViewModels;

/// <summary>DesktopBoxViewModel 的项目集合部分：项目加载、排序模式与格位分配。</summary>
public sealed partial class DesktopBoxViewModel
{

    public Task LoadAsync() => RefreshItemsAsync(null);

    private Task RefreshAfterCommitAsync() => RefreshItemsAsync(_drawerService.Changes.Revision);

    internal async Task RefreshItemsAsync(long? revision, StartupBoxItems? initialItems = null)
    {
        try
        {
            await _itemsRefresh.RunAsync(IsTodoBox ? null : revision, () => LoadItemsCoreAsync(initialItems));
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to load desktop box.");
            StatusText = exception.Message;
        }
    }

    private async Task LoadItemsCoreAsync(StartupBoxItems? initialItems)
    {
        if (IsTodoBox)
        {
            Items.ReplaceAll([]);
            await _todos.LoadAsync();
            UpdateGridCanvasSize();
            return;
        }

        // Each desktop box owns its layout settings. The manager restores the preset
        // before the window is created so boxes can use different icon sizes.

        var items = initialItems?.Take(BoxId, _drawerService.Changes.Revision)
            ?? await _drawerService.GetItemsAsync(BoxId);
        var isPixelated = IsPixelStyle;
        var existingById = Items.ToDictionary(item => item.Id);
        var nextItems = new List<DrawerItemViewModel>(items.Count);

        foreach (var item in items)
        {
            if (!existingById.TryGetValue(item.Id, out var itemViewModel)
                || !itemViewModel.TryUpdateModel(item))
            {
                itemViewModel = new DrawerItemViewModel(
                    item,
                    Name,
                    isPixelated,
                    GetIconPixelSize(isPixelated),
                    _logger);
            }

            itemViewModel.RequestIconSize(GetIconPixelSize(isPixelated));
            nextItems.Add(itemViewModel);
        }

        if (IsFreeSort)
        {
            // 自由排序：按持久化格位摆放（含无格位项目的空位分配）。
            var positions = Layout.ResolveItemPositions(items);
            foreach (var itemViewModel in nextItems)
            {
                var itemPosition = positions[itemViewModel.Id];
                itemViewModel.SetGridPosition(itemPosition.Column, itemPosition.Row, LayoutSettings);
            }

            Items.Synchronize(nextItems);
        }
        else
        {
            // 自动排序：按排序键行优先展示；不写库，自由布局不受污染。
            var ordered = await Task.Run(() => SortDrawerItems(nextItems, _drawerItemSortMode));
            var sortedPositions = Layout.AssignSortedGridPositions(ordered);
            foreach (var itemViewModel in ordered)
            {
                var itemPosition = sortedPositions[itemViewModel.Id];
                itemViewModel.SetGridPosition(itemPosition.Column, itemPosition.Row, LayoutSettings);
            }

            Items.Synchronize(ordered);
        }

        StatusText = Items.Count == 0 ? Strings.Get("DropFilesHere") : Strings.Get("Synced");
        UpdateGridCanvasSize();
        OnPropertyChanged(nameof(ItemCountLabel));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowFileEmptyState));
        RefreshDrawerPreview();
    }

    public void ReleaseHiddenWindowItems()
    {
        Items.ReplaceAll([]);
        DrawerPreviewItems.Clear();
        DrawerCoverTiles.Clear();
        DrawerSecondaryItems.ReplaceAll([]);
        TodoItems.Clear();
        UpdateGridCanvasSize();
        OnPropertyChanged(nameof(ItemCountLabel));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowFileEmptyState));
    }

    /// <summary>
    /// 当全局“图标名称（悬停提示）”模式切换时，刷新各文件条目以重绘其悬停提示文本。
    /// </summary>
    public void RefreshItemHoverDisplayTexts()
    {
        foreach (var item in Items)
        {
            item.RaiseHoverDisplayTextChanged();
        }

        foreach (var item in DrawerSecondaryItems)
        {
            item.RaiseHoverDisplayTextChanged();
        }
    }

    private async Task OpenItemAsync(DrawerItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            await _drawerService.OpenItemAsync(item.Id, _launcher);
            StatusText = Strings.Format("Opened", item.DisplayName);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to open desktop box item.");
            StatusText = exception.Message;
        }
    }

    private async Task DeleteItemAsync(DrawerItemViewModel? item)
    {
        if (item is null || IsBusy)
        {
            return;
        }

        try
        {
            IsBusy = true;
            var result = await _drawerService.DeleteItemFromBoxAsync(BoxId, item.Id);
            await RefreshAfterCommitAsync();
            StatusText = result.StatusMessage;
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException)
                _logger.Error(exception, "Failed to delete desktop box item.");
            StatusText = exception.Message;
            FileMoveFailed?.Invoke(StatusText);
        }
        finally { IsBusy = false; }
    }

    public async Task LoadSortModeAsync(StartupSettingsSnapshot? snapshot = null)
    {
        if (!SupportsSorting)
        {
            return;
        }

        var saved = await ReadSettingAsync(GetBoxSortModeSettingKey(BoxId), snapshot);
        if (saved is null && IsDrawerBox)
        {
            // 迁移抽屉盒旧的 DrawerSortMode: 设置值。
            saved = await ReadSettingAsync(GetDrawerSortModeSettingKey(BoxId), snapshot);
        }

        ApplyDrawerSortMode(
            Enum.TryParse<DrawerItemSortMode>(saved, ignoreCase: true, out var sortMode)
                ? sortMode
                : DrawerItemSortMode.Free);
    }

    /// <summary>
    /// 应用排序模式；返回是否有变化。变化时调用方应触发重新加载以重排显示。
    /// </summary>
    public bool ApplyDrawerSortMode(DrawerItemSortMode sortMode)
    {
        if (_drawerItemSortMode == sortMode)
        {
            return false;
        }

        _drawerItemSortMode = sortMode;
        OnPropertyChanged(nameof(DrawerItemSortMode));
        OnPropertyChanged(nameof(IsFreeSort));
        return true;
    }

    internal static string GetDrawerSortModeSettingKey(Guid boxId) =>
        $"{DrawerSortModeSettingPrefix}{boxId:N}";

    internal static string GetBoxSortModeSettingKey(Guid boxId) =>
        $"BoxSortMode:{boxId:N}";

    internal static IReadOnlyList<DrawerItemViewModel> SortDrawerItems(
        IReadOnlyList<DrawerItemViewModel> items,
        DrawerItemSortMode sortMode,
        Func<DrawerItemViewModel, DrawerItemSortMode, (long Size, DateTime ModifiedDateUtc)>? readMetadata = null)
        => DrawerItemSorter.SortDrawerItems(items, sortMode, readMetadata);
}
