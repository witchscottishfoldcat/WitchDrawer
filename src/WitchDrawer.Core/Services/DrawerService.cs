using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Services;

/// <summary>Stable API for drawer clients. Each file workflow shares the same journal and operation gate.</summary>
public sealed class DrawerService : ISettingsStore
{
    private readonly AppPaths _paths;
    private readonly DrawerRepository _repository;
    private readonly FileOperationCoordinator _operations;
    private readonly BoxService _boxes;
    private readonly BoxQueryService _queries;
    private readonly FileImportService _imports;
    private readonly FileTransferService _transfers;
    private readonly FileRestoreService _restores;
    private readonly FileCommandService _commands;
    public ISettingsStore Settings { get; }
    public BoxChangeNotifier Changes { get; }
    public IReadOnlyList<string> RecoveryWarnings => _operations.RecoveryWarnings;

    internal SemaphoreSlim FileOperationGate => _operations.Gate;
    internal Task CompleteJournaledOperationAsync(PendingFileOperation operation)
        => _operations.CompleteJournaledOperationAsync(operation);

    public DrawerService(AppPaths paths, DrawerRepository repository, BoxChangeNotifier? changes = null,
        IAuthorizedFileMover? authorizedMover = null, Func<string, IRenameSource?>? openRenameSource = null)
    {
        _paths = paths;
        _repository = repository;
        Settings = new SettingsService(repository);
        Changes = changes ?? new BoxChangeNotifier();
        var storage = new BoxStoragePathResolver(paths);
        _operations = new FileOperationCoordinator(repository.Items, repository.Journal, paths, storage,
            authorizedMover, Changes, openRenameSource);
        _boxes = new BoxService(repository.Boxes, repository.Items, storage);
        _queries = new BoxQueryService(repository.Items, repository.Search, _operations);
        _imports = new FileImportService(repository.Boxes, repository.Items, storage, _operations, Changes);
        _transfers = new FileTransferService(repository.Boxes, repository.Items, storage, _operations, Changes);
        _restores = new FileRestoreService(repository.Boxes, repository.Items, repository.Journal, storage, _operations, Changes);
        _commands = new FileCommandService(repository.Boxes, repository.Items, repository.Journal, paths, storage, _operations, Changes);
    }

    /// <summary>
    /// 启动初始化整体在后台线程执行：SQLite 的异步 API 可能同步完成，
    /// 恢复日志扫描与路径修复中的文件存在检查都不应占用界面线程。
    /// 顺序必须保持：恢复未完成操作 → 修复存储路径 → 默认盒子检查。
    /// </summary>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => InitializeCoreAsync(cancellationToken), cancellationToken);

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        _paths.EnsureCreated();
        await _repository.InitializeAsync(cancellationToken);
        await _operations.RecoverPendingFileOperationsAsync(cancellationToken);
        await _boxes.RepairStoredPathsAsync(cancellationToken);
        await _boxes.EnsureDefaultBoxesAsync(cancellationToken);
    }

    public Task<IReadOnlyList<Box>> GetBoxesAsync(CancellationToken cancellationToken = default)
        => _boxes.GetBoxesAsync(cancellationToken);

    public Task ReorderBoxesAsync(
        IReadOnlyList<Guid> orderedBoxIds,
        CancellationToken cancellationToken = default)
        => _boxes.ReorderBoxesAsync(orderedBoxIds, cancellationToken);

    public Task<Box> CreateBoxAsync(string name, BoxType type, CancellationToken cancellationToken = default)
        => _boxes.CreateBoxAsync(name, type, cancellationToken);

    public Task RenameBoxAsync(Guid boxId, string newName, CancellationToken cancellationToken = default)
        => _boxes.RenameBoxAsync(boxId, newName, cancellationToken);

    public Task<IReadOnlyList<DrawerItem>> GetItemsAsync(Guid boxId, CancellationToken cancellationToken = default)
        => _queries.GetItemsAsync(boxId, cancellationToken);

    public Task<IReadOnlyList<DrawerItem>> GetAllItemsAsync(CancellationToken cancellationToken = default)
        => _queries.GetAllItemsAsync(cancellationToken);

    public Task<(int Total, IReadOnlyList<DrawerItem> Items)> GetQuickPageAsync(
        string query, int limit, CancellationToken cancellationToken = default)
        => _queries.GetQuickPageAsync(query, limit, cancellationToken);

    public Task<IReadOnlyList<DrawerItem>> GetItemsForBoxesAsync(IReadOnlyCollection<Guid> boxIds,
        CancellationToken cancellationToken = default)
        => _queries.GetItemsForBoxesAsync(boxIds, cancellationToken);

    public Task<IReadOnlyList<DrawerItem>> SearchItemsAsync(string query, int limit = 200, CancellationToken cancellationToken = default)
        => _queries.SearchItemsAsync(query, limit, cancellationToken);

    public Task OpenItemAsync(Guid itemId, IFileLauncher launcher, CancellationToken cancellationToken = default)
        => _queries.OpenItemAsync(itemId, launcher, cancellationToken);

    public Task<DrawerItem> ImportPathAsync(
        Guid boxId,
        string sourcePath,
        int? gridColumn = null,
        int? gridRow = null,
        CancellationToken cancellationToken = default,
        int capacity = int.MaxValue)
        => _imports.ImportPathAsync(boxId, sourcePath, gridColumn, gridRow, cancellationToken, capacity);

    public Task<FileImportResult> ImportPathsAsync(Guid boxId, IReadOnlyList<FileImportRequest> requests,
        int capacity = int.MaxValue, CancellationToken cancellationToken = default, int? mappingListIndex = null)
        => _imports.ImportPathsAsync(boxId, requests, capacity, cancellationToken, mappingListIndex);

    public Task UpdateItemGridPositionAsync(
        Guid itemId,
        int? gridColumn,
        int? gridRow,
        CancellationToken cancellationToken = default,
        Guid? expectedBoxId = null)
        => _transfers.UpdateItemGridPositionAsync(itemId, gridColumn, gridRow, cancellationToken, expectedBoxId);

    public Task UpdateItemGridPositionsAsync(
        IReadOnlyDictionary<Guid, (int GridColumn, int GridRow)> positions,
        CancellationToken cancellationToken = default,
        Guid? expectedBoxId = null)
        => _transfers.UpdateItemGridPositionsAsync(positions, cancellationToken, expectedBoxId);

    public Task MoveItemToBoxAsync(
        Guid itemId,
        Guid targetBoxId,
        int? gridColumn = null,
        int? gridRow = null,
        CancellationToken cancellationToken = default,
        int capacity = int.MaxValue,
        Guid? expectedBoxId = null,
        int? mappingListIndex = null)
        => _transfers.MoveItemToBoxAsync(itemId, targetBoxId, gridColumn, gridRow, cancellationToken, capacity, expectedBoxId, mappingListIndex);

    public Task<string> ExportItemToDirectoryAsync(
        Guid itemId,
        string targetDirectory,
        CancellationToken cancellationToken = default,
        Guid? expectedBoxId = null)
        => _transfers.ExportItemToDirectoryAsync(itemId, targetDirectory, cancellationToken, expectedBoxId);

    public Task<ItemDeleteResult> DeleteItemAsync(Guid itemId, CancellationToken cancellationToken = default)
        => _restores.DeleteItemAsync(itemId, cancellationToken);

    public Task<ItemDeleteResult> DeleteItemFromBoxAsync(Guid boxId, Guid itemId, CancellationToken cancellationToken = default)
        => _restores.DeleteItemFromBoxAsync(boxId, itemId, cancellationToken);

    public Task<BoxDeleteResult> DeleteBoxAsync(Guid boxId, CancellationToken cancellationToken = default)
        => _restores.DeleteBoxAsync(boxId, cancellationToken);

    public Task<DrawerItem> GetItemInBoxAsync(Guid boxId, Guid itemId, CancellationToken cancellationToken = default)
        => _commands.GetItemInBoxAsync(boxId, itemId, cancellationToken);

    /// <summary>
    /// Runs several file operations in a row without reopening the database from scratch for each.
    /// The work stays on the caller's context; opening and closing the database do not.
    /// </summary>
    public async Task RunBatchAsync(Func<Task> work)
    {
        var connection = await Task.Run(() => _repository.Journal.OpenIdleConnectionAsync(CancellationToken.None));
        try
        {
            await work();
        }
        finally
        {
            await Task.Run(connection.Dispose);
        }
    }

    public Task<DrawerItem> CopyPathToBoxAsync(Guid boxId, string sourcePath, CancellationToken cancellationToken = default,
        int capacity = int.MaxValue)
        => _commands.CopyPathToBoxAsync(boxId, sourcePath, cancellationToken, capacity);

    public Task<DrawerItem> RenameItemAsync(Guid boxId, Guid itemId, string newName, CancellationToken cancellationToken = default)
        => _commands.RenameItemAsync(boxId, itemId, newName, cancellationToken);

    public static void ValidateItemName(string name)
        => FileCommandService.ValidateItemName(name);

    // Compatibility for existing callers. New settings components depend on ISettingsStore.
    public Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
        => Settings.GetSettingAsync(key, cancellationToken);

    public Task<IReadOnlyDictionary<string, string>> GetAllSettingsAsync(CancellationToken cancellationToken = default)
        => Settings.GetAllSettingsAsync(cancellationToken);

    public Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
        => Settings.SetSettingAsync(key, value, cancellationToken);

    public Task<bool> DeleteSettingAsync(string key, CancellationToken cancellationToken = default)
        => Settings.DeleteSettingAsync(key, cancellationToken);
}
