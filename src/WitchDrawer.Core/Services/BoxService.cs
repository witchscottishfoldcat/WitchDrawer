using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Services;

internal sealed class BoxService(
    BoxRepository boxesRepo,
    ItemRepository itemsRepo,
    BoxStoragePathResolver _storage)
{
    public Task<IReadOnlyList<Box>> GetBoxesAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => boxesRepo.GetBoxesAsync(cancellationToken), cancellationToken);
    }

    public Task ReorderBoxesAsync(
        IReadOnlyList<Guid> orderedBoxIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedBoxIds);
        var requestedIds = orderedBoxIds.ToArray();
        return Task.Run(() => ReorderBoxesCoreAsync(requestedIds, cancellationToken), cancellationToken);
    }

    private async Task ReorderBoxesCoreAsync(Guid[] orderedBoxIds, CancellationToken cancellationToken)
    {
        if (orderedBoxIds.Distinct().Count() != orderedBoxIds.Length)
        {
            throw new ArgumentException("Box order cannot contain duplicate ids.", nameof(orderedBoxIds));
        }

        var existingBoxes = await boxesRepo.GetBoxesAsync(cancellationToken);
        var existingIds = existingBoxes.Select(box => box.Id).ToHashSet();
        if (orderedBoxIds.Length != existingIds.Count || orderedBoxIds.Any(id => !existingIds.Contains(id)))
        {
            throw new ArgumentException(
                "Box order must contain every existing box exactly once.",
                nameof(orderedBoxIds));
        }

        await boxesRepo.UpdateBoxSortOrdersAsync(orderedBoxIds, cancellationToken);
    }

    public Task<Box> CreateBoxAsync(string name, BoxType type, CancellationToken cancellationToken = default)
        => Task.Run(() => CreateBoxCoreAsync(name, type, cancellationToken), cancellationToken);

    private async Task<Box> CreateBoxCoreAsync(string name, BoxType type, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Box name cannot be empty.", nameof(name));
        }

        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var storagePath = type is BoxType.Normal or BoxType.Pixel or BoxType.Drawer
            ? _storage.EnsureDirectory(id)
            : null;

        var box = new Box(
            id,
            name.Trim(),
            type,
            storagePath,
            await boxesRepo.GetNextBoxSortOrderAsync(cancellationToken),
            now,
            now);

        await boxesRepo.AddBoxAsync(box, cancellationToken);
        return box;
    }

    public Task RenameBoxAsync(Guid boxId, string newName, CancellationToken cancellationToken = default)
        => Task.Run(() => RenameBoxCoreAsync(boxId, newName, cancellationToken), cancellationToken);

    private async Task RenameBoxCoreAsync(Guid boxId, string newName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            throw new ArgumentException("Box name cannot be empty.", nameof(newName));
        }

        var box = await boxesRepo.GetBoxAsync(boxId, cancellationToken)
            ?? throw new InvalidOperationException("Box does not exist.");

        await boxesRepo.UpdateBoxNameAsync(boxId, newName.Trim(), cancellationToken);
    }

    internal async Task RepairStoredPathsAsync(CancellationToken cancellationToken)
    {
        var boxes = await boxesRepo.GetBoxesAsync(cancellationToken);
        var roots = new Dictionary<Guid, string>();
        foreach (var box in boxes.Where(box => box.Type is BoxType.Normal or BoxType.Pixel or BoxType.Drawer))
        {
            var root = _storage.ExpectedPath(box.Id);
            // Offline storage must retain its original records.
            if (!Directory.Exists(root)) continue;
            if (box.StoragePath is not null && !PathSafety.PathsEqual(box.StoragePath, root))
                await boxesRepo.UpdateBoxStoragePathAsync(box.Id, root, cancellationToken);
            roots.Add(box.Id, root + Path.DirectorySeparatorChar);
        }

        foreach (var item in await itemsRepo.GetPathRepairCandidatesAsync(roots, cancellationToken))
        {
            var name = Path.GetFileName(item.StoredPath);
            if (string.IsNullOrWhiteSpace(name)) continue;
            var expected = Path.Combine(roots[item.BoxId], name);
            if (!PathSafety.PathsEqual(item.StoredPath, expected)
                && (File.Exists(expected) || Directory.Exists(expected)))
                await itemsRepo.UpdateItemStoredPathAsync(item.Id, expected, cancellationToken);
        }
    }

    internal async Task EnsureDefaultBoxesAsync(CancellationToken cancellationToken)
    {
        var boxes = await boxesRepo.GetBoxesAsync(cancellationToken);
        if (boxes.Count > 0)
        {
            return;
        }

        await CreateBoxAsync(Strings.Get("NormalBox"), BoxType.Normal, cancellationToken);
        await CreateBoxAsync(Strings.Get("MappingBox"), BoxType.Mapping, cancellationToken);
    }
}
