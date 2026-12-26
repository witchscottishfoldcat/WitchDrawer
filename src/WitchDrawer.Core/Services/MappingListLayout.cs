using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Services;

internal static class MappingListLayout
{
    // Called under the file operation gate. List order is persisted in grid order.
    // Keep occupied slots and fill gaps for new references and older rows without coordinates.
    internal static async Task<Dictionary<Guid, (int GridColumn, int GridRow)>> InsertAsync(
        ItemRepository repository, Guid boxId, int index, IList<DrawerItem> incoming, CancellationToken token)
    {
        var existing = await repository.GetItemsAsync(boxId, token);
        index = Math.Clamp(index, 0, existing.Count);
        var slots = new HashSet<(int Column, int Row)>();
        foreach (var item in existing)
        {
            if (item.GridColumn is >= 0 && item.GridRow is >= 0)
                slots.Add((item.GridColumn.Value, item.GridRow.Value));
        }

        // Match the adaptive grid's initial columns (0 through 4).
        var columns = Math.Max(5, slots.Count == 0 ? 0 : slots.Max(slot => slot.Column) + 1);
        for (var i = 0; slots.Count < existing.Count + incoming.Count; i++)
            slots.Add((i % columns, i / columns));

        var ordered = slots.OrderBy(slot => slot.Row).ThenBy(slot => slot.Column).ToArray();
        var shifts = new Dictionary<Guid, (int, int)>();
        for (var i = 0; i < existing.Count; i++)
        {
            var item = existing[i];
            var slot = ordered[i < index ? i : i + incoming.Count];
            if (item.GridColumn != slot.Column || item.GridRow != slot.Row)
                shifts.Add(item.Id, slot);
        }
        for (var i = 0; i < incoming.Count; i++)
        {
            var slot = ordered[index + i];
            incoming[i] = incoming[i] with { GridColumn = slot.Column, GridRow = slot.Row };
        }
        return shifts;
    }
}
