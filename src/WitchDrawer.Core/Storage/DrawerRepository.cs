using WitchDrawer.Core.Localization;
using Microsoft.Data.Sqlite;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;
using static WitchDrawer.Core.Storage.StorageRecords;

namespace WitchDrawer.Core.Storage;

public sealed class SqliteCompatibilityException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public sealed class DrawerRepository
{
    private readonly string _databasePath;
    private readonly IAppLogger? _logger;
    private volatile bool _migrationWriteLockHeld;
    private volatile bool _migrationPromoted;

    internal void MarkMigrationPromoted() => _migrationPromoted = true;

    public DrawerRepository(string databasePath, IAppLogger? logger = null)
    {
        _databasePath = databasePath;
        _logger = logger;
        Boxes = new BoxRepository(() => CreateConnection());
        Items = new ItemRepository(() => CreateConnection());
        Search = new SearchRepository(() => CreateConnection());
        Todos = new TodoRepository(() => CreateConnection());
        Journal = new FileJournalRepository(() => CreateConnection());
        Settings = new SettingsRepository(() => CreateConnection());
    }

    internal BoxRepository Boxes { get; }
    internal ItemRepository Items { get; }
    internal SearchRepository Search { get; }
    internal TodoRepository Todos { get; }
    internal FileJournalRepository Journal { get; }
    internal SettingsRepository Settings { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var databaseDirectory = Path.GetDirectoryName(_databasePath);
        if (string.IsNullOrWhiteSpace(databaseDirectory))
        {
            throw new InvalidOperationException(Strings.Get("InvalidDatabasePath") + _databasePath);
        }

        try
        {
            Directory.CreateDirectory(databaseDirectory);

            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var version = connection.ServerVersion;
            _logger?.Info($"SQLite version: {version}");
            await CheckSqliteCompatibilityAsync(connection, version, cancellationToken);

            // journal_mode 需要在同目录创建旁路文件；单独执行便于定位 Error 14。
            await ExecuteNonQueryAsync(connection, "PRAGMA journal_mode=WAL;", cancellationToken);

            await ExecuteNonQueryAsync(
                connection,
                """
                CREATE TABLE IF NOT EXISTS Boxes (
                    Id TEXT PRIMARY KEY,
                    Name TEXT NOT NULL,
                    Type INTEGER NOT NULL,
                    StoragePath TEXT NULL,
                    SortOrder INTEGER NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Items (
                    Id TEXT PRIMARY KEY,
                    BoxId TEXT NOT NULL,
                    DisplayName TEXT NOT NULL,
                    ItemKind INTEGER NOT NULL,
                    SourcePath TEXT NULL,
                    StoredPath TEXT NULL,
                    SortOrder INTEGER NOT NULL,
                    GridColumn INTEGER NULL,
                    GridRow INTEGER NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    FOREIGN KEY(BoxId) REFERENCES Boxes(Id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS AppSettings (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS PendingFileOperations (
                    Id TEXT PRIMARY KEY,
                    Kind INTEGER NOT NULL,
                    ItemId TEXT NOT NULL,
                    SourcePath TEXT NOT NULL,
                    TargetPath TEXT NOT NULL,
                    IsDirectory INTEGER NOT NULL,
                    ResultItemJson TEXT NULL
                );

                CREATE TABLE IF NOT EXISTS StorageMigrationState (
                    Id INTEGER PRIMARY KEY CHECK (Id = 1),
                    TargetDirectory TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Todos (
                    Id TEXT PRIMARY KEY,
                    BoxId TEXT NOT NULL,
                    Title TEXT NOT NULL,
                    IsCompleted INTEGER NOT NULL,
                    IsArchived INTEGER NOT NULL DEFAULT 0,
                    SortOrder INTEGER NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    CompletedAt TEXT NULL,
                    ArchivedAt TEXT NULL,
                    FOREIGN KEY(BoxId) REFERENCES Boxes(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_Items_BoxId ON Items(BoxId);
                CREATE INDEX IF NOT EXISTS IX_Items_DisplayName ON Items(DisplayName);
                CREATE UNIQUE INDEX IF NOT EXISTS IX_PendingFileOperations_ItemId ON PendingFileOperations(ItemId);
                CREATE UNIQUE INDEX IF NOT EXISTS IX_PendingFileOperations_SourcePath ON PendingFileOperations(SourcePath COLLATE NOCASE);
                CREATE UNIQUE INDEX IF NOT EXISTS IX_PendingFileOperations_TargetPath ON PendingFileOperations(TargetPath COLLATE NOCASE);
                """,
                cancellationToken);

            await EnsureColumnAsync(connection, "Items", "GridColumn", "INTEGER NULL", cancellationToken);
            await EnsureColumnAsync(connection, "PendingFileOperations", "IsCompensating", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            // Persist the write barrier in the old database. It also rejects writes from
            // connections opened before migration and from a later accidental old-root startup.
            foreach (var table in new[] { "Boxes", "Items", "AppSettings", "Todos", "PendingFileOperations" })
            {
                foreach (var action in new[] { "INSERT", "UPDATE", "DELETE" })
                {
                    await ExecuteNonQueryAsync(connection, $"""
                        CREATE TRIGGER IF NOT EXISTS FreezeAfterMigration_{table}_{action}
                        BEFORE {action} ON {table}
                        WHEN EXISTS (SELECT 1 FROM StorageMigrationState)
                        BEGIN SELECT RAISE(ABORT, '数据已迁移，旧目录已停止写入，请重启 WitchDrawer。'); END;
                        """, cancellationToken);
                }
            }
            await ExecuteNonQueryAsync(connection, """
                CREATE TRIGGER IF NOT EXISTS ProtectPendingBoxDeletion
                BEFORE DELETE ON Boxes
                WHEN EXISTS (
                    SELECT 1 FROM PendingFileOperations p
                    LEFT JOIN Items i ON i.Id = p.ItemId
                    WHERE i.BoxId = OLD.Id OR json_extract(p.ResultItemJson, '$.BoxId') = OLD.Id
                )
                BEGIN SELECT RAISE(ABORT, '盒子包含待恢复的文件操作，请完成恢复后再删除。'); END;
                """, cancellationToken);
            await EnsureColumnAsync(connection, "Items", "GridRow", "INTEGER NULL", cancellationToken);
            await ExecuteNonQueryAsync(connection, """
                CREATE INDEX IF NOT EXISTS IX_Items_QuickOrder ON Items(
                    COALESCE(GridRow, 1000000), COALESCE(GridColumn, 1000000), SortOrder, DisplayName);
                """, cancellationToken);
            await EnsureColumnAsync(connection, "Todos", "BoxId", "TEXT NULL", cancellationToken);
            await EnsureColumnAsync(connection, "Todos", "IsArchived", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            await EnsureColumnAsync(connection, "Todos", "ArchivedAt", "TEXT NULL", cancellationToken);
            await RecoverLegacyTodosAsync(connection, cancellationToken);
            await ExecuteNonQueryAsync(
                connection,
                "CREATE INDEX IF NOT EXISTS IX_Todos_BoxStateSort ON Todos(BoxId, IsCompleted, SortOrder);",
                cancellationToken);
            await ExecuteNonQueryAsync(
                connection,
                "CREATE INDEX IF NOT EXISTS IX_Todos_BoxArchiveStateSort ON Todos(BoxId, IsArchived, IsCompleted, SortOrder);",
                cancellationToken);
        }
        catch (Exception exception) when (IsDatabaseAccessFailure(exception))
        {
            throw CreateDatabaseAccessException(databaseDirectory, exception);
        }
    }

    /// <summary>
    /// 将 WAL 日志完整回写主数据库文件并截断旁路文件。
    /// 数据目录迁移前调用，保证 witchdrawer.db 单文件即为完整数据。
    /// </summary>
    public async Task CheckpointAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken);
    }

    internal async Task CopyConsistentDatabaseAsync(
        string targetDatabasePath,
        Func<Task> copyFilesAsync,
        Func<Task> validateFilesAsync,
        Func<Task> finalizeAsync,
        CancellationToken cancellationToken = default,
        string? migrationTargetDirectory = null)
    {
        await using var lockConnection = CreateConnection();
        await lockConnection.OpenAsync(cancellationToken);
        var state = lockConnection.CreateCommand();
        state.CommandText = "SELECT COUNT(*) FROM StorageMigrationState;";
        if (Convert.ToInt32(await state.ExecuteScalarAsync(cancellationToken)) != 0)
        {
            throw new InvalidOperationException(Strings.Get("DataHasMigratedRestartBeforeContinuing"));
        }
        var versionBeforeCopy = await ReadDataVersionAsync(lockConnection, cancellationToken);

        // Keep the expensive tree copy and validation outside SQLite's writer lock. A changed
        // data_version catches any Core write that completed while the files were copied.
        await copyFilesAsync();
        await validateFilesAsync();
        _migrationWriteLockHeld = true;
        var transactionStarted = false;
        try
        {
            await ExecuteNonQueryAsync(lockConnection, "BEGIN IMMEDIATE;", cancellationToken);
            transactionStarted = true;
            if (await ReadDataVersionAsync(lockConnection, cancellationToken) != versionBeforeCopy)
            {
                throw new InvalidOperationException(Strings.Get("DataChangedDuringMigrationTryAgain"));
            }

            var pendingCommand = lockConnection.CreateCommand();
            pendingCommand.CommandText = "SELECT COUNT(*) FROM PendingFileOperations;";
            if (Convert.ToInt32(await pendingCommand.ExecuteScalarAsync(cancellationToken)) != 0)
            {
                throw new InvalidOperationException(Strings.Get("FileMovesAreIncompleteTryMigratingTheDataFolder"));
            }

            cancellationToken.ThrowIfCancellationRequested();
            await Task.Run(() =>
            {
                using var source = CreateConnection(allowMigrationLock: true);
                source.Open();
                var targetBuilder = new SqliteConnectionStringBuilder
                {
                    DataSource = targetDatabasePath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                };
                using var target = new SqliteConnection(targetBuilder.ToString());
                target.Open();
                source.BackupDatabase(target);
                if (migrationTargetDirectory is not null)
                    RebaseStoredPaths(target, migrationTargetDirectory);
            }, cancellationToken);
            if (migrationTargetDirectory is not null)
            {
                var freeze = lockConnection.CreateCommand();
                freeze.CommandText = "INSERT INTO StorageMigrationState (Id, TargetDirectory) VALUES (1, $target);";
                freeze.Parameters.AddWithValue("$target", migrationTargetDirectory);
                await freeze.ExecuteNonQueryAsync(cancellationToken);
            }
            await finalizeAsync();
        }
        finally
        {
            try
            {
                if (transactionStarted)
                {
                    await ExecuteNonQueryAsync(lockConnection,
                        _migrationPromoted ? "COMMIT;" : "ROLLBACK;", CancellationToken.None);
                }
            }
            finally
            {
                _migrationWriteLockHeld = false;
            }
        }
    }

    private void RebaseStoredPaths(SqliteConnection snapshot, string targetRoot)
    {
        // Only migration knows both trusted roots. Startup repair cannot infer
        // ownership from a missing filename, and the original database must stay intact.
        var oldBoxes = new AppPaths(Path.GetDirectoryName(Path.GetFullPath(_databasePath))!).BoxesDirectory;
        var newBoxes = new AppPaths(targetRoot).BoxesDirectory;
        snapshot.CreateFunction<string, string, string>("rebase_storage", (boxId, path) =>
        {
            var folder = Guid.Parse(boxId).ToString("N");
            var name = Path.GetFileName(path);
            if (!Path.IsPathFullyQualified(path) || name is "" or "." or ".."
                || !PathSafety.PathsEqual(Path.GetDirectoryName(path), Path.Combine(oldBoxes, folder)))
                return path;
            return Path.Combine(newBoxes, folder, name);
        });
        using var command = snapshot.CreateCommand();
        command.CommandText = """
            UPDATE Items SET StoredPath = rebase_storage(BoxId, StoredPath)
            WHERE StoredPath IS NOT NULL AND BoxId IN (
                SELECT Id FROM Boxes WHERE Type IN ($normal, $pixel, $drawer)
            );
            """;
        command.Parameters.AddWithValue("$normal", (int)BoxType.Normal);
        command.Parameters.AddWithValue("$pixel", (int)BoxType.Pixel);
        command.Parameters.AddWithValue("$drawer", (int)BoxType.Drawer);
        command.ExecuteNonQuery();
    }

    private static async Task<long> ReadDataVersionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "PRAGMA data_version;";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public Task<IReadOnlyList<Box>> GetBoxesAsync(CancellationToken cancellationToken = default)
        => Boxes.GetBoxesAsync(cancellationToken);

    public Task<Box?> GetBoxAsync(Guid boxId, CancellationToken cancellationToken = default)
        => Boxes.GetBoxAsync(boxId, cancellationToken);

    public Task AddBoxAsync(Box box, CancellationToken cancellationToken = default)
        => Boxes.AddBoxAsync(box, cancellationToken);

    public Task UpdateBoxNameAsync(Guid boxId, string newName, CancellationToken cancellationToken = default)
        => Boxes.UpdateBoxNameAsync(boxId, newName, cancellationToken);

    public Task UpdateBoxStoragePathAsync(
        Guid boxId,
        string storagePath,
        CancellationToken cancellationToken = default)
        => Boxes.UpdateBoxStoragePathAsync(boxId, storagePath, cancellationToken);

    public Task UpdateBoxSortOrdersAsync(
        IReadOnlyList<Guid> orderedBoxIds,
        CancellationToken cancellationToken = default)
        => Boxes.UpdateBoxSortOrdersAsync(orderedBoxIds, cancellationToken);

    public Task RemoveBoxAsync(Guid boxId, CancellationToken cancellationToken = default)
        => Boxes.RemoveBoxAsync(boxId, cancellationToken);

    public Task<int> GetNextBoxSortOrderAsync(CancellationToken cancellationToken = default)
        => Boxes.GetNextBoxSortOrderAsync(cancellationToken);

    public Task<IReadOnlyList<DrawerItem>> GetItemsAsync(Guid? boxId = null, CancellationToken cancellationToken = default)
        => Items.GetItemsAsync(boxId, cancellationToken);

    internal Task<IReadOnlyList<DrawerItem>> GetItemsForBoxesAsync(IReadOnlyCollection<Guid> boxIds,
        CancellationToken cancellationToken)
        => Items.GetItemsForBoxesAsync(boxIds, cancellationToken);

    public Task<DrawerItem?> GetItemAsync(Guid itemId, CancellationToken cancellationToken = default)
        => Items.GetItemAsync(itemId, cancellationToken);

    public Task AddItemAsync(DrawerItem item, CancellationToken cancellationToken = default)
        => Items.AddItemAsync(item, cancellationToken);

    public Task UpdateItemStoredPathAsync(
        Guid itemId,
        string storedPath,
        CancellationToken cancellationToken = default)
        => Items.UpdateItemStoredPathAsync(itemId, storedPath, cancellationToken);

    public Task UpdateItemGridPositionAsync(
        Guid itemId,
        int? gridColumn,
        int? gridRow,
        CancellationToken cancellationToken = default)
        => Items.UpdateItemGridPositionAsync(itemId, gridColumn, gridRow, cancellationToken);

    public Task UpdateItemGridPositionsAsync(
        IReadOnlyDictionary<Guid, (int GridColumn, int GridRow)> positions,
        CancellationToken cancellationToken = default)
        => Items.UpdateItemGridPositionsAsync(positions, cancellationToken);

    public Task MoveItemToBoxAsync(
        DrawerItem item,
        Guid targetBoxId,
        string displayName,
        string? sourcePath,
        string? storedPath,
        int sortOrder,
        int? gridColumn,
        int? gridRow,
        CancellationToken cancellationToken = default)
        => Items.MoveItemToBoxAsync(item, targetBoxId, displayName, sourcePath, storedPath, sortOrder, gridColumn, gridRow, cancellationToken);

    public Task RemoveItemAsync(Guid itemId, CancellationToken cancellationToken = default)
        => Items.RemoveItemAsync(itemId, cancellationToken);

    public Task<int> GetNextItemSortOrderAsync(Guid boxId, CancellationToken cancellationToken = default)
        => Items.GetNextItemSortOrderAsync(boxId, cancellationToken);

    public Task<IReadOnlyList<DrawerItem>> SearchItemsAsync(string query, int limit = 200, CancellationToken cancellationToken = default)
        => Search.SearchItemsAsync(query, limit, cancellationToken);

    internal static string EscapeLikePattern(string value)
        => SearchRepository.EscapeLikePattern(value);

    public Task<IReadOnlyList<TodoItem>> GetTodosAsync(
        Guid boxId,
        CancellationToken cancellationToken = default)
        => Todos.GetTodosAsync(boxId, cancellationToken);

    internal Task<bool> MoveTodoAsync(Guid boxId, Guid itemId, Guid anchorId, bool completed,
        bool after, CancellationToken token)
        => Todos.MoveTodoAsync(boxId, itemId, anchorId, completed, after, token);

    public Task<IReadOnlyList<TodoItem>> GetArchivedTodosAsync(
        Guid? boxId = null,
        CancellationToken cancellationToken = default)
        => Todos.GetArchivedTodosAsync(boxId, cancellationToken);

    public Task<TodoItem?> GetTodoAsync(Guid todoId, CancellationToken cancellationToken = default)
        => Todos.GetTodoAsync(todoId, cancellationToken);

    public Task AddTodoAsync(TodoItem todo, CancellationToken cancellationToken = default)
        => Todos.AddTodoAsync(todo, cancellationToken);

    public Task<int> ArchiveCompletedTodosAsync(
        Guid boxId,
        DateTimeOffset archivedAt,
        CancellationToken cancellationToken = default)
        => Todos.ArchiveCompletedTodosAsync(boxId, archivedAt, cancellationToken);

    public Task UpdateTodoArchiveStateAsync(
        Guid todoId,
        bool isArchived,
        DateTimeOffset? archivedAt,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
        => Todos.UpdateTodoArchiveStateAsync(todoId, isArchived, archivedAt, updatedAt, cancellationToken);

    public Task UpdateTodoCompletionAsync(
        Guid todoId,
        bool isCompleted,
        DateTimeOffset? completedAt,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
        => Todos.UpdateTodoCompletionAsync(todoId, isCompleted, completedAt, updatedAt, cancellationToken);

    public Task UpdateTodoTitleAsync(
        Guid todoId,
        string title,
        string expectedTitle,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
        => Todos.UpdateTodoTitleAsync(todoId, title, expectedTitle, updatedAt, cancellationToken);

    public Task RemoveTodoAsync(Guid todoId, CancellationToken cancellationToken = default, bool? expectedArchived = null)
        => Todos.RemoveTodoAsync(todoId, cancellationToken, expectedArchived);

    public Task<int> GetNextTodoSortOrderAsync(
        Guid boxId,
        CancellationToken cancellationToken = default)
        => Todos.GetNextTodoSortOrderAsync(boxId, cancellationToken);

    internal Task AddPendingFileOperationAsync(
        PendingFileOperation operation,
        CancellationToken cancellationToken = default,
        int capacity = int.MaxValue)
        => Journal.AddPendingFileOperationAsync(operation, cancellationToken, capacity);

    internal Task<IReadOnlyList<PendingFileOperation>> GetPendingFileOperationsAsync(
        CancellationToken cancellationToken = default)
        => Journal.GetPendingFileOperationsAsync(cancellationToken);

    internal Task RemovePendingFileOperationAsync(
        Guid operationId,
        CancellationToken cancellationToken = default)
        => Journal.RemovePendingFileOperationAsync(operationId, cancellationToken);

    internal Task BeginFileOperationCompensationAsync(Guid operationId)
        => Journal.BeginFileOperationCompensationAsync(operationId);

    internal Task CompletePendingFileOperationAsync(
        PendingFileOperation operation,
        CancellationToken cancellationToken = default)
        => Journal.CompletePendingFileOperationAsync(operation, cancellationToken);

    internal Task<bool> RemoveMissingItemUnlessPendingAsync(
        Guid itemId,
        string storedPath,
        CancellationToken cancellationToken = default)
        => Journal.RemoveMissingItemUnlessPendingAsync(itemId, storedPath, cancellationToken);

    public Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
        => Settings.GetSettingAsync(key, cancellationToken);

    public Task<IReadOnlyDictionary<string, string>> GetAllSettingsAsync(CancellationToken cancellationToken = default)
        => Settings.GetAllSettingsAsync(cancellationToken);

    public Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
        => Settings.SetSettingAsync(key, value, cancellationToken);

    public Task<bool> DeleteSettingAsync(string key, CancellationToken cancellationToken = default)
        => Settings.DeleteSettingAsync(key, cancellationToken);

    /// <summary>
    /// SQLite C 结果码 SQLITE_CANTOPEN。
    /// </summary>
    private const int SqliteErrorUnableToOpen = 14;

    private SqliteConnection CreateConnection(bool allowMigrationLock = false)
    {
        if (_migrationWriteLockHeld && !allowMigrationLock)
        {
            throw new InvalidOperationException(Strings.Get("DataMigrationIsFinishingTryThisOperationLater"));
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            ForeignKeys = true,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // WAL 只解决读写并发；写写并发下默认 busy_timeout=0 会立即抛 SQLITE_BUSY。
            // 给写操作一个短暂的等待窗口，避免重叠写入（如逐项删除循环中又来导入）直接报错冒到 UI。
            DefaultTimeout = 5,
            // 避免连接池复用导致旁路文件句柄残留，便于排查目录权限问题。
            Pooling = false
        };

        return new SqliteConnection(builder.ToString());
    }

    private InvalidOperationException CreateDatabaseAccessException(string databaseDirectory, Exception exception)
    {
        return new InvalidOperationException(
            Strings.Get("CannotOpenOrWriteToTheSQLiteDatabase")
            + Environment.NewLine
            + Strings.Get("Database")
            + _databasePath
            + Environment.NewLine
            + Strings.Get("Folder2")
            + databaseDirectory
            + Environment.NewLine
            + Strings.Get("MakeSureThisFolderIsWritableOrSetThe")
            + AppPaths.DataDirectoryEnvironmentVariableName
            + Strings.Get("ToAWritablePath"),
            exception);
    }

    private static bool IsDatabaseAccessFailure(Exception exception)
    {
        if (exception is SqliteException sqliteException
            && sqliteException.SqliteErrorCode == SqliteErrorUnableToOpen)
        {
            return true;
        }

        // 目录创建失败、只读卷、路径冲突等 IO 问题同样应给出可操作的数据目录提示。
        return exception is IOException or UnauthorizedAccessException;
    }

    internal static async Task CheckSqliteCompatibilityAsync(
        SqliteConnection connection, string version, CancellationToken cancellationToken)
    {
        // Settings use UPSERT. JSON support varies by build even at the same version.
        if (Version.TryParse(version, out var parsed) && parsed < new Version(3, 24))
            throw new SqliteCompatibilityException(Strings.Format("SqliteVersionTooOld", version));

        using var command = connection.CreateCommand();
        command.CommandText = """SELECT json_extract(value, '$.id') FROM json_each('[{"id":1}]');""";
        try
        {
            await command.ExecuteScalarAsync(cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 &&
            (ex.Message.Contains("no such table: json_each", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("no such function: json_extract", StringComparison.OrdinalIgnoreCase)))
        {
            throw new SqliteCompatibilityException(Strings.Format("SqliteJsonUnavailable", version), ex);
        }
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string commandText,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string tableName,
        string columnName,
        string columnDefinition,
        CancellationToken cancellationToken)
    {
        var existingColumnsCommand = connection.CreateCommand();
        existingColumnsCommand.CommandText = $"PRAGMA table_info({tableName});";

        await using (var reader = await existingColumnsCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
        await alterCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RecoverLegacyTodosAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        // Pre-box versions stored global tasks. Also repair databases opened by
        // versions that added BoxId without assigning those existing rows.
        using var hasLegacy = connection.CreateCommand();
        hasLegacy.CommandText = "SELECT EXISTS (SELECT 1 FROM Todos WHERE BoxId IS NULL);";
        if (Convert.ToInt32(await hasLegacy.ExecuteScalarAsync(cancellationToken)) == 0) return;

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        hasLegacy.Transaction = transaction;
        // A simultaneous initialization may have recovered them while we waited.
        if (Convert.ToInt32(await hasLegacy.ExecuteScalarAsync(cancellationToken)) == 0) return;

        var boxId = Guid.NewGuid().ToString();
        using var createBox = connection.CreateCommand();
        createBox.Transaction = transaction;
        createBox.CommandText = """
            INSERT INTO Boxes (Id, Name, Type, StoragePath, SortOrder, CreatedAt, UpdatedAt)
            VALUES ($id, $name, $type, NULL,
                (SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Boxes), $now, $now);
            """;
        createBox.Parameters.AddWithValue("$id", boxId);
        createBox.Parameters.AddWithValue("$name", Strings.Get("RecoveredTaskBox"));
        createBox.Parameters.AddWithValue("$type", (int)BoxType.Todo);
        createBox.Parameters.AddWithValue("$now", ToDb(DateTimeOffset.UtcNow));
        await createBox.ExecuteNonQueryAsync(cancellationToken);

        using var assignTasks = connection.CreateCommand();
        assignTasks.Transaction = transaction;
        assignTasks.CommandText = "UPDATE Todos SET BoxId = $boxId WHERE BoxId IS NULL;";
        assignTasks.Parameters.AddWithValue("$boxId", boxId);
        await assignTasks.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
