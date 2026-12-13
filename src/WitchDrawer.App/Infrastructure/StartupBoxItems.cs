using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;

namespace WitchDrawer.App.Infrastructure;

/// <summary>Single-use per-box slices of the startup read. A concurrent commit
/// invalidates the remaining slices before any new window can display stale rows.</summary>
internal sealed class StartupBoxItems
{
    private readonly long _revision;
    private readonly Dictionary<Guid, List<DrawerItem>> _rows;

    private StartupBoxItems(long revision, IReadOnlyCollection<Guid> ids, IReadOnlyList<DrawerItem> rows)
    {
        _revision = revision;
        _rows = ids.ToDictionary(id => id, _ => new List<DrawerItem>());
        foreach (var row in rows) _rows[row.BoxId].Add(row);
    }

    internal static async Task<StartupBoxItems> ReadAsync(DrawerService service, IReadOnlyCollection<Guid> ids)
    {
        var revision = service.Changes.Revision;
        var rows = await service.GetItemsForBoxesAsync(ids).ConfigureAwait(false);
        return new StartupBoxItems(revision, ids, rows);
    }

    internal IReadOnlyList<DrawerItem>? Take(Guid boxId, long revision)
    {
        if (revision != _revision) _rows.Clear();
        return _rows.Remove(boxId, out var rows) ? rows : null;
    }
}
