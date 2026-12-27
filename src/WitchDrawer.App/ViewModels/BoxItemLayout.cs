using WitchDrawer.Core.Models;

namespace WitchDrawer.App.ViewModels;

/// <summary>A snapshot of the grid constraints shared by drag previews and persisted layout.</summary>
internal readonly record struct BoxItemLayout(BoxSizeModeState SizeMode)
{
    internal bool TryFindFreeSlotInFixedBounds(
        int startColumn,
        int startRow,
        HashSet<(int Column, int Row)> occupiedSlots,
        out (int Column, int Row) slot)
    {
        var columns = SizeMode.Columns;
        var rows = SizeMode.Rows;
        var preferred = (
            Math.Clamp(startColumn, 0, columns - 1),
            Math.Clamp(startRow, 0, rows - 1));
        if (!occupiedSlots.Contains(preferred))
        {
            slot = preferred;
            return true;
        }

        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                if (!occupiedSlots.Contains((column, row)))
                {
                    slot = (column, row);
                    return true;
                }
            }
        }

        slot = preferred;
        return false;
    }

    /// <summary>
    /// 自动排序模式的格位分配：按排序后的顺序行优先填充。不写库——仅显示层。
    /// 自适应模式沿用已保存的自由布局列宽（至少 4 列），因此隐藏或重启后列数不变；
    /// 固定模式 wrap 到 m 列并钳制在边界内。
    /// </summary>
    internal Dictionary<Guid, (int Column, int Row)> AssignSortedGridPositions(
        IReadOnlyList<DrawerItemViewModel> orderedItems)
    {
        var wrapColumns = SizeMode.IsFixed
            ? Math.Max(1, SizeMode.Columns)
            : Math.Max(4, orderedItems.Select(item => (item.Model.GridColumn ?? 0) + 1).DefaultIfEmpty().Max());
        var positions = new Dictionary<Guid, (int Column, int Row)>(orderedItems.Count);
        for (var index = 0; index < orderedItems.Count; index++)
        {
            var column = index % wrapColumns;
            var row = index / wrapColumns;
            if (SizeMode.IsFixed)
            {
                // 超出容量的历史数据退化为边界内重叠（保持可见可选中）。
                column = Math.Min(column, SizeMode.Columns - 1);
                row = Math.Min(row, SizeMode.Rows - 1);
            }

            positions[orderedItems[index].Id] = (column, row);
        }

        return positions;
    }

    internal Dictionary<Guid, (int Column, int Row)> ResolveItemPositions(IReadOnlyList<DrawerItem> items)
    {
        var positions = new Dictionary<Guid, (int Column, int Row)>();
        var usedSlots = new HashSet<(int Column, int Row)>();
        var nextColumn = 0;
        var nextRow = 0;
        var maxUsedColumn = 0;

        foreach (var item in items)
        {
            (int Column, int Row)? persisted = item.GridColumn >= 0 && item.GridRow >= 0
                ? (item.GridColumn.Value, item.GridRow.Value)
                : null;
            // 固定模式：越界的持久化格位（如经未做约束的入口导入）视为无格位，在边界内重排。
            if (persisted is { } persistedSlot
                && SizeMode.IsFixed
                && (persistedSlot.Column >= SizeMode.Columns || persistedSlot.Row >= SizeMode.Rows))
            {
                persisted = null;
            }

            (int Column, int Row) slot;
            if (persisted is { } validSlot && !usedSlots.Contains(validSlot))
            {
                slot = validSlot;
            }
            else if (SizeMode.IsFixed)
            {
                // 固定模式在 m×n 边界内找空位；满载时退化为钳制后的首选格
                // （项目重叠但保持可见可操作，优于渲染到窗口外永久丢失）。
                TryFindFreeSlotInFixedBounds(nextColumn, nextRow, usedSlots, out slot);
            }
            else
            {
                slot = FindFirstFreeSlot(
                    nextColumn,
                    nextRow,
                    usedSlots,
                    maxUsedColumn);
            }

            usedSlots.Add(slot);
            positions[item.Id] = slot;
            maxUsedColumn = Math.Max(maxUsedColumn, slot.Column);
            nextColumn = slot.Column + 1;
            nextRow = slot.Row;
        }

        return positions;
    }

    internal (int Column, int Row) FindFirstFreeSlot(
        int startColumn,
        int startRow,
        HashSet<(int Column, int Row)> occupiedSlots,
        int? knownMaxOccupiedColumn = null)
    {

        var column = Math.Max(0, startColumn);
        var row = Math.Max(0, startRow);
        var maxOccupiedColumn = knownMaxOccupiedColumn
            ?? (occupiedSlots.Count > 0 ? occupiedSlots.Max(slot => slot.Column) : 0);
        var wrapColumn = Math.Max(4, Math.Max(column, maxOccupiedColumn));

        while (occupiedSlots.Contains((column, row)))
        {
            column++;
            if (column > wrapColumn)
            {
                column = Math.Max(0, startColumn);
                row++;
            }
        }

        return (column, row);
    }

    internal (int Column, int Row) NormalizeGridSlot(int column, int row)
    {
        return (Math.Max(0, column), Math.Max(0, row));
    }
}
