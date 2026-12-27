using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Services;

internal sealed class BoxQueryService(
    ItemRepository itemsRepo,
    SearchRepository searchRepo,
    FileOperationCoordinator _operations)
{
    // SQLite's async APIs can execute synchronously. Offload the entire operation,
    // including its first query and path checks, before returning to WPF callers.
    public Task<IReadOnlyList<DrawerItem>> GetItemsAsync(Guid boxId, CancellationToken cancellationToken = default)
        => Task.Run(() => GetItemsCoreAsync(boxId, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DrawerItem>> GetItemsCoreAsync(Guid boxId, CancellationToken cancellationToken)
    {
        await _operations.RetryPendingRecoveryOnReadAsync(cancellationToken);
        // A missing path may be a temporary rename or an inaccessible file. Reads must
        // preserve the row containing the original location needed for restoration.
        return await itemsRepo.GetItemsAsync(boxId, cancellationToken);
    }

    public Task<IReadOnlyList<DrawerItem>> GetAllItemsAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => GetAllItemsCoreAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DrawerItem>> GetAllItemsCoreAsync(CancellationToken cancellationToken)
    {
        await _operations.RetryPendingRecoveryOnReadAsync(cancellationToken);
        return await itemsRepo.GetItemsAsync(null, cancellationToken);
    }

    public Task<(int Total, IReadOnlyList<DrawerItem> Items)> GetQuickPageAsync(
        string query, int limit, CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            await _operations.RetryPendingRecoveryOnReadAsync(cancellationToken);
            return await itemsRepo.ReadQuickPageAsync(query.Trim(), limit, cancellationToken);
        }, cancellationToken);

    public Task<IReadOnlyList<DrawerItem>> GetItemsForBoxesAsync(IReadOnlyCollection<Guid> boxIds,
        CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            await _operations.RetryPendingRecoveryOnReadAsync(cancellationToken);
            return await itemsRepo.GetItemsForBoxesAsync(boxIds, cancellationToken);
        }, cancellationToken);

    public Task<IReadOnlyList<DrawerItem>> SearchItemsAsync(string query, int limit = 200, CancellationToken cancellationToken = default)
        => Task.Run(() => SearchItemsCoreAsync(query, limit, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DrawerItem>> SearchItemsCoreAsync(string query, int limit, CancellationToken cancellationToken)
    {
        await _operations.RetryPendingRecoveryOnReadAsync(cancellationToken);
        return await searchRepo.SearchItemsAsync(query.Trim(), limit, cancellationToken);
    }

    public async Task OpenItemAsync(Guid itemId, IFileLauncher launcher, CancellationToken cancellationToken = default)
    {
        var item = await Task.Run(() => itemsRepo.GetItemAsync(itemId, cancellationToken), cancellationToken)
            ?? throw new InvalidOperationException("Item does not exist.");

        var path = item.EffectivePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Item has no file path.");
        }

        await launcher.OpenAsync(path, cancellationToken);
    }
}
