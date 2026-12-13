using System.Collections.Specialized;
using System.ComponentModel;
using WitchDrawer.App.Infrastructure;

namespace WitchDrawer.App.ViewModels;

internal sealed class BoxDropGrid(ResettableObservableCollection<DrawerItemViewModel> items)
{
    internal bool IsTracking => _isDropCacheTracking;

    internal (int Column, int Row) GetExtents(int version)
    {
        EnsureDropGridCache(version);
        return (_dropMaxColumn, _dropMaxRow);
    }

    // OLE repeats DragOver in the same cell. Build occupancy/extents only when the
    // collection or an item's actual slot changes, and reuse the resolved target.
    // Item notifications also cover direct SetGridPosition calls before a layout
    // version is published; collection notifications cover same-count replacements.
    private readonly HashSet<(int Column, int Row)> _occupiedDropSlots = [];
    private readonly HashSet<(int Column, int Row)> _movingItemDropSlots = [];
    private readonly Dictionary<DrawerItemViewModel, int> _observedDropItems = [];
    private readonly Dictionary<Guid, (int Index, int Count)> _dropItemIndices = [];
    private bool _isDropCacheTracking;
    private bool _dropGridCacheDirty = true;
    private int _dropGridCacheVersion = -1;
    private int _dropMaxColumn;
    private int _dropMaxRow;
    private bool _movingItemDropSlotsDirty = true;
    private Guid? _cachedMovingItemId;
    private int _movingItemDropMaxColumn;
    private bool _hasDropSlotResult;
    private (int Column, int Row) _dropSlotTarget;
    private Guid? _dropSlotMovingItemId;
    private BoxSizeModeState _dropSlotSizeMode = BoxSizeModeState.Adaptive;
    private bool _dropSlotUsesFixedBounds;
    private bool _dropSlotIsAvailable;
    private (int Column, int Row) _dropSlotResult;

    internal int GetDropItemCount(int version, Guid? movingItemId)
    {
        EnsureDropGridCache(version);
        return items.Count - (movingItemId is Guid id && _dropItemIndices.TryGetValue(id, out var item)
            ? item.Count
            : 0);
    }

    internal int GetDropItemIndex(int version, Guid itemId)
    {
        EnsureDropGridCache(version);
        return _dropItemIndices.TryGetValue(itemId, out var item) ? item.Index : -1;
    }

    internal bool TryGetCachedDropSlot(
        int version, BoxItemLayout layout,
        int targetColumn,
        int targetRow,
        Guid? movingItemId,
        bool useFixedBounds,
        out (int Column, int Row) slot)
    {
        EnsureDropGridCache(version);
        var target = (targetColumn, targetRow);
        if (_hasDropSlotResult && _dropSlotTarget == target
            && _dropSlotMovingItemId == movingItemId && _dropSlotSizeMode == layout.SizeMode
            && _dropSlotUsesFixedBounds == useFixedBounds)
        {
            slot = _dropSlotResult;
            return _dropSlotIsAvailable;
        }

        var occupiedSlots = _occupiedDropSlots;
        var maxColumn = _dropMaxColumn;
        if (movingItemId is Guid id)
        {
            if (_movingItemDropSlotsDirty || _cachedMovingItemId != id)
            {
                _movingItemDropSlots.Clear();
                _movingItemDropMaxColumn = 0;
                foreach (var item in items)
                {
                    if (item.Id != id)
                    {
                        if (_movingItemDropSlots.Count == 0)
                        {
                            _movingItemDropMaxColumn = item.GridColumn;
                        }
                        else
                        {
                            _movingItemDropMaxColumn = Math.Max(_movingItemDropMaxColumn, item.GridColumn);
                        }

                        _movingItemDropSlots.Add((item.GridColumn, item.GridRow));
                    }
                }

                _cachedMovingItemId = id;
                _movingItemDropSlotsDirty = false;
            }

            occupiedSlots = _movingItemDropSlots;
            maxColumn = _movingItemDropMaxColumn;
        }

        bool available;
        if (useFixedBounds)
        {
            available = layout.TryFindFreeSlotInFixedBounds(targetColumn, targetRow, occupiedSlots, out slot);
        }
        else
        {
            var normalized = layout.NormalizeGridSlot(targetColumn, targetRow);
            slot = layout.FindFirstFreeSlot(normalized.Column, normalized.Row, occupiedSlots, maxColumn);
            available = true;
        }

        _dropSlotTarget = target;
        _dropSlotMovingItemId = movingItemId;
        _dropSlotSizeMode = layout.SizeMode;
        _dropSlotUsesFixedBounds = useFixedBounds;
        _dropSlotResult = slot;
        _dropSlotIsAvailable = available;
        _hasDropSlotResult = true;
        return available;
    }

    private void EnsureDropGridCache(int version)
    {
        if (!_isDropCacheTracking)
        {
            _isDropCacheTracking = true;
            items.CollectionChanged += OnDropItemsChanged;
            foreach (var item in items)
            {
                ObserveDropItem(item);
            }
        }

        if (!_dropGridCacheDirty && _dropGridCacheVersion == version)
        {
            return;
        }

        _occupiedDropSlots.Clear();
        _dropItemIndices.Clear();
        _dropMaxColumn = 0;
        _dropMaxRow = 0;
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            _occupiedDropSlots.Add((item.GridColumn, item.GridRow));
            _dropMaxColumn = index == 0 ? item.GridColumn : Math.Max(_dropMaxColumn, item.GridColumn);
            _dropMaxRow = index == 0 ? item.GridRow : Math.Max(_dropMaxRow, item.GridRow);
            _dropItemIndices[item.Id] = _dropItemIndices.TryGetValue(item.Id, out var prior)
                ? (prior.Index, prior.Count + 1)
                : (index, 1);
        }

        _dropGridCacheVersion = version;
        _dropGridCacheDirty = false;
        _movingItemDropSlotsDirty = true;
        _hasDropSlotResult = false;
    }

    private void OnDropItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var item in _observedDropItems.Keys)
            {
                item.PropertyChanged -= OnDropItemPositionChanged;
            }

            _observedDropItems.Clear();
            foreach (var item in items)
            {
                ObserveDropItem(item);
            }
        }
        else if (e.Action != NotifyCollectionChangedAction.Move)
        {
            if (e.OldItems is not null)
            {
                foreach (DrawerItemViewModel item in e.OldItems)
                {
                    var count = _observedDropItems[item];
                    if (count == 1)
                    {
                        item.PropertyChanged -= OnDropItemPositionChanged;
                        _observedDropItems.Remove(item);
                    }
                    else
                    {
                        _observedDropItems[item] = count - 1;
                    }
                }
            }

            if (e.NewItems is not null)
            {
                foreach (DrawerItemViewModel item in e.NewItems)
                {
                    ObserveDropItem(item);
                }
            }
        }

        _dropGridCacheDirty = true;
        if (items.Count == 0)
        {
            // Hidden windows release their item models. Release the drag cache's
            // backing arrays too, instead of retaining a former large box's size.
            _observedDropItems.TrimExcess();
            _occupiedDropSlots.Clear();
            _occupiedDropSlots.TrimExcess();
            _movingItemDropSlots.Clear();
            _movingItemDropSlots.TrimExcess();
            _dropItemIndices.Clear();
            _dropItemIndices.TrimExcess();
        }
    }

    private void ObserveDropItem(DrawerItemViewModel item)
    {
        if (_observedDropItems.TryGetValue(item, out var count))
        {
            _observedDropItems[item] = count + 1;
        }
        else
        {
            _observedDropItems.Add(item, 1);
            item.PropertyChanged += OnDropItemPositionChanged;
        }
    }

    private void OnDropItemPositionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(DrawerItemViewModel.GridColumn) or nameof(DrawerItemViewModel.GridRow))
        {
            _dropGridCacheDirty = true;
        }
    }
}
