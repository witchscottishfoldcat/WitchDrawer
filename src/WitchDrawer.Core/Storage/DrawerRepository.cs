using WitchDrawer.Core.Localization;
using Microsoft.Data.Sqlite;
using WitchDrawer.Core.Models;
using System.Text.Json;

namespace WitchDrawer.Core.Storage;

public sealed class DrawerRepository
{
    private readonly string _databasePath;
    private volatile bool _migrationWriteLockHeld;
    private volatile bool _migrationPromoted;

    internal void MarkMigrationPromoted() => _migrationPromoted = true;

    public DrawerRepository(string databasePath)
    {
        _databasePath = databasePath;
        Settings = new SettingsRepository(() => CreateConnection());
    }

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

    private static async Task<long> ReadDataVersionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "PRAGMA data_version;";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<Box>> GetBoxesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, Name, Type, StoragePath, SortOrder, CreatedAt, UpdatedAt
            FROM Boxes
            ORDER BY SortOrder, Name;
            """;

        var boxes = new List<Box>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            boxes.Add(ReadBox(reader));
        }

        return boxes;
    }

    public async Task<Box?> GetBoxAsync(Guid boxId, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, Name, Type, StoragePath, SortOrder, CreatedAt, UpdatedAt
            FROM Boxes
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", boxId.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadBox(reader) : null;
    }

    public async Task AddBoxAsync(Box box, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO Boxes (Id, Name, Type, StoragePath, SortOrder, CreatedAt, UpdatedAt)
            VALUES ($id, $name, $type, $storagePath, $sortOrder, $createdAt, $updatedAt);
            """;
        command.Parameters.AddWithValue("$id", box.Id.ToString());
        command.Parameters.AddWithValue("$name", box.Name);
        command.Parameters.AddWithValue("$type", (int)box.Type);
        command.Parameters.AddWithValue("$storagePath", (object?)box.StoragePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$sortOrder", box.SortOrder);
        command.Parameters.AddWithValue("$createdAt", ToDb(box.CreatedAt));
        command.Parameters.AddWithValue("$updatedAt", ToDb(box.UpdatedAt));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateBoxNameAsync(Guid boxId, string newName, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE Boxes
            SET Name = $name, UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", boxId.ToString());
        command.Parameters.AddWithValue("$name", newName);
        command.Parameters.AddWithValue("$updatedAt", ToDb(DateTimeOffset.UtcNow));

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Box does not exist.");
        }
    }

    public async Task UpdateBoxStoragePathAsync(
        Guid boxId,
        string storagePath,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE Boxes
            SET StoragePath = $storagePath, UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", boxId.ToString());
        command.Parameters.AddWithValue("$storagePath", storagePath);
        command.Parameters.AddWithValue("$updatedAt", ToDb(DateTimeOffset.UtcNow));

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Box does not exist.");
        }
    }

    public async Task UpdateBoxSortOrdersAsync(
        IReadOnlyList<Guid> orderedBoxIds,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText =
            """
            UPDATE Boxes
            SET SortOrder = $sortOrder, UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        var idParameter = command.Parameters.Add("$id", SqliteType.Text);
        var sortOrderParameter = command.Parameters.Add("$sortOrder", SqliteType.Integer);
        var updatedAtParameter = command.Parameters.Add("$updatedAt", SqliteType.Text);
        var updatedAt = ToDb(DateTimeOffset.UtcNow);

        for (var index = 0; index < orderedBoxIds.Count; index++)
        {
            idParameter.Value = orderedBoxIds[index].ToString();
            sortOrderParameter.Value = index;
            updatedAtParameter.Value = updatedAt;

            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("Cannot reorder a box that does not exist.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RemoveBoxAsync(Guid boxId, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var removeTodosCommand = connection.CreateCommand();
        removeTodosCommand.Transaction = (SqliteTransaction)transaction;
        removeTodosCommand.CommandText = "DELETE FROM Todos WHERE BoxId = $id;";
        removeTodosCommand.Parameters.AddWithValue("$id", boxId.ToString());
        await removeTodosCommand.ExecuteNonQueryAsync(cancellationToken);

        var removeBoxCommand = connection.CreateCommand();
        removeBoxCommand.Transaction = (SqliteTransaction)transaction;
        removeBoxCommand.CommandText = "DELETE FROM Boxes WHERE Id = $id;";
        removeBoxCommand.Parameters.AddWithValue("$id", boxId.ToString());
        if (await removeBoxCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Box does not exist.");
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public Task<IReadOnlyList<DrawerItem>> GetItemsAsync(Guid? boxId = null, CancellationToken cancellationToken = default)
        => ReadItemsAsync(boxId, null, cancellationToken);

    internal Task<IReadOnlyList<DrawerItem>> GetItemsForBoxesAsync(IReadOnlyCollection<Guid> boxIds,
        CancellationToken cancellationToken)
        => ReadItemsAsync(null, JsonSerializer.Serialize(boxIds), cancellationToken);

    private async Task<IReadOnlyList<DrawerItem>> ReadItemsAsync(Guid? boxId, string? boxIds,
        CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        var filter = string.Empty;
        if (boxId is Guid id)
        {
            filter = "WHERE BoxId = $boxId";
            command.Parameters.AddWithValue("$boxId", id.ToString());
        }
        else if (boxIds is not null)
        {
            filter = "WHERE BoxId IN (SELECT value FROM json_each($boxIds))";
            command.Parameters.AddWithValue("$boxIds", boxIds);
        }
        command.CommandText = $"""
            SELECT Id, BoxId, DisplayName, ItemKind, SourcePath, StoredPath, SortOrder, CreatedAt, UpdatedAt, GridColumn, GridRow
            FROM Items
            {filter}
            ORDER BY COALESCE(GridRow, 1000000), COALESCE(GridColumn, 1000000), SortOrder, DisplayName;
            """;

        var items = new List<DrawerItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    public async Task<IReadOnlyList<DrawerItem>> SearchItemsAsync(string query, int limit = 200, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, BoxId, DisplayName, ItemKind, SourcePath, StoredPath, SortOrder, CreatedAt, UpdatedAt, GridColumn, GridRow
            FROM Items
            WHERE $query = '' OR DisplayName LIKE $like ESCAPE '\' OR SourcePath LIKE $like ESCAPE '\' OR StoredPath LIKE $like ESCAPE '\'
            ORDER BY COALESCE(GridRow, 1000000), COALESCE(GridColumn, 1000000), SortOrder, DisplayName
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$query", query);
        command.Parameters.AddWithValue("$like", $"%{EscapeLikePattern(query)}%");
        command.Parameters.AddWithValue("$limit", limit);

        var items = new List<DrawerItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    internal static string EscapeLikePattern(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("%", "\\%")
            .Replace("_", "\\_");
    }

    public async Task<DrawerItem?> GetItemAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, BoxId, DisplayName, ItemKind, SourcePath, StoredPath, SortOrder, CreatedAt, UpdatedAt, GridColumn, GridRow
            FROM Items
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", itemId.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadItem(reader) : null;
    }

    public async Task AddItemAsync(DrawerItem item, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO Items (Id, BoxId, DisplayName, ItemKind, SourcePath, StoredPath, SortOrder, GridColumn, GridRow, CreatedAt, UpdatedAt)
            VALUES ($id, $boxId, $displayName, $itemKind, $sourcePath, $storedPath, $sortOrder, $gridColumn, $gridRow, $createdAt, $updatedAt);
            """;
        command.Parameters.AddWithValue("$id", item.Id.ToString());
        command.Parameters.AddWithValue("$boxId", item.BoxId.ToString());
        command.Parameters.AddWithValue("$displayName", item.DisplayName);
        command.Parameters.AddWithValue("$itemKind", (int)item.ItemKind);
        command.Parameters.AddWithValue("$sourcePath", (object?)item.SourcePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$storedPath", (object?)item.StoredPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$sortOrder", item.SortOrder);
        command.Parameters.AddWithValue("$gridColumn", (object?)item.GridColumn ?? DBNull.Value);
        command.Parameters.AddWithValue("$gridRow", (object?)item.GridRow ?? DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", ToDb(item.CreatedAt));
        command.Parameters.AddWithValue("$updatedAt", ToDb(item.UpdatedAt));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateItemStoredPathAsync(
        Guid itemId,
        string storedPath,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE Items
            SET StoredPath = $storedPath, UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", itemId.ToString());
        command.Parameters.AddWithValue("$storedPath", storedPath);
        command.Parameters.AddWithValue("$updatedAt", ToDb(DateTimeOffset.UtcNow));

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Item does not exist.");
        }
    }

    public async Task UpdateItemGridPositionAsync(
        Guid itemId,
        int? gridColumn,
        int? gridRow,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE Items
            SET GridColumn = $gridColumn,
                GridRow = $gridRow,
                UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", itemId.ToString());
        command.Parameters.AddWithValue("$gridColumn", (object?)gridColumn ?? DBNull.Value);
        command.Parameters.AddWithValue("$gridRow", (object?)gridRow ?? DBNull.Value);
        command.Parameters.AddWithValue("$updatedAt", ToDb(DateTimeOffset.UtcNow));

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Item does not exist.");
        }
    }

    public async Task UpdateItemGridPositionsAsync(
        IReadOnlyDictionary<Guid, (int GridColumn, int GridRow)> positions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(positions);
        if (positions.Count == 0)
        {
            return;
        }

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText =
            """
            UPDATE Items
            SET GridColumn = $gridColumn,
                GridRow = $gridRow,
                UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        var idParameter = command.Parameters.Add("$id", SqliteType.Text);
        var columnParameter = command.Parameters.Add("$gridColumn", SqliteType.Integer);
        var rowParameter = command.Parameters.Add("$gridRow", SqliteType.Integer);
        var updatedAtParameter = command.Parameters.Add("$updatedAt", SqliteType.Text);
        updatedAtParameter.Value = ToDb(DateTimeOffset.UtcNow);

        foreach (var (itemId, position) in positions)
        {
            idParameter.Value = itemId.ToString();
            columnParameter.Value = position.GridColumn;
            rowParameter.Value = position.GridRow;
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("Item does not exist.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task MoveItemToBoxAsync(
        DrawerItem item,
        Guid targetBoxId,
        string displayName,
        string? sourcePath,
        string? storedPath,
        int sortOrder,
        int? gridColumn,
        int? gridRow,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE Items
            SET BoxId = $boxId,
                DisplayName = $displayName,
                SourcePath = $sourcePath,
                StoredPath = $storedPath,
                SortOrder = $sortOrder,
                GridColumn = $gridColumn,
                GridRow = $gridRow,
                UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", item.Id.ToString());
        command.Parameters.AddWithValue("$boxId", targetBoxId.ToString());
        command.Parameters.AddWithValue("$displayName", displayName);
        command.Parameters.AddWithValue("$sourcePath", (object?)sourcePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$storedPath", (object?)storedPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$sortOrder", sortOrder);
        command.Parameters.AddWithValue("$gridColumn", (object?)gridColumn ?? DBNull.Value);
        command.Parameters.AddWithValue("$gridRow", (object?)gridRow ?? DBNull.Value);
        command.Parameters.AddWithValue("$updatedAt", ToDb(DateTimeOffset.UtcNow));

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Item does not exist.");
        }
    }

    public async Task RemoveItemAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Items WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", itemId.ToString());

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Item does not exist.");
        }
    }

    public async Task<IReadOnlyList<TodoItem>> GetTodosAsync(
        Guid boxId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, BoxId, Title, IsCompleted, SortOrder, CreatedAt, UpdatedAt, CompletedAt, IsArchived, ArchivedAt
            FROM Todos
            WHERE BoxId = $boxId AND IsArchived = 0
            ORDER BY IsCompleted, SortOrder, CreatedAt, Id;
            """;
        command.Parameters.AddWithValue("$boxId", boxId.ToString());

        var todos = new List<TodoItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            todos.Add(ReadTodo(reader));
        }

        return todos;
    }

    internal async Task<bool> MoveTodoAsync(Guid boxId, Guid itemId, Guid anchorId, bool completed,
        bool after, CancellationToken token)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(token);
        using var transaction = connection.BeginTransaction();
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = """
            SELECT Id, SortOrder FROM Todos
            WHERE BoxId = $box AND IsArchived = 0 AND IsCompleted = $completed
            ORDER BY SortOrder, CreatedAt, Id;
            """;
        read.Parameters.AddWithValue("$box", boxId.ToString());
        read.Parameters.AddWithValue("$completed", completed);
        var ids = new List<Guid>();
        var ranks = new List<int>();
        using (var reader = await read.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                ids.Add(Guid.Parse(reader.GetString(0)));
                ranks.Add(reader.GetInt32(1));
            }
        }

        var from = ids.IndexOf(itemId);
        var anchor = ids.IndexOf(anchorId);
        if (from < 0 || anchor < 0)
            throw new InvalidOperationException(Strings.Get("TodoOrderChanged"));
        var to = anchor + (after ? 1 : 0) - (from < anchor ? 1 : 0);
        if (itemId == anchorId || from == to) return false;
        ids.RemoveAt(from);
        ids.Insert(to, itemId);

        // Keep existing slots, including gaps left by undoable deletions.
        // Reassign the whole group only when older items have tied ranks.
        var tied = ranks.Distinct().Count() != ranks.Count;
        var first = tied ? 0 : Math.Min(from, to);
        var last = tied ? ids.Count - 1 : Math.Max(from, to);
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE Todos SET SortOrder = $rank WHERE Id = $id AND SortOrder <> $rank;";
        var rank = update.Parameters.Add("$rank", SqliteType.Integer);
        var id = update.Parameters.Add("$id", SqliteType.Text);
        for (var i = first; i <= last; i++)
        {
            rank.Value = tied ? i : ranks[i];
            id.Value = ids[i].ToString();
            await update.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return true;
    }

    public async Task<IReadOnlyList<TodoItem>> GetArchivedTodosAsync(
        Guid? boxId = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText = boxId is null
            ? """
              SELECT Id, BoxId, Title, IsCompleted, SortOrder, CreatedAt, UpdatedAt, CompletedAt, IsArchived, ArchivedAt
              FROM Todos
              WHERE IsArchived = 1
              ORDER BY ArchivedAt DESC, UpdatedAt DESC;
              """
            : """
              SELECT Id, BoxId, Title, IsCompleted, SortOrder, CreatedAt, UpdatedAt, CompletedAt, IsArchived, ArchivedAt
              FROM Todos
              WHERE BoxId = $boxId AND IsArchived = 1
              ORDER BY ArchivedAt DESC, UpdatedAt DESC;
              """;
        if (boxId is not null)
        {
            command.Parameters.AddWithValue("$boxId", boxId.Value.ToString());
        }

        var todos = new List<TodoItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            todos.Add(ReadTodo(reader));
        }

        return todos;
    }

    public async Task<TodoItem?> GetTodoAsync(Guid todoId, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, BoxId, Title, IsCompleted, SortOrder, CreatedAt, UpdatedAt, CompletedAt, IsArchived, ArchivedAt
            FROM Todos
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", todoId.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadTodo(reader) : null;
    }

    public async Task AddTodoAsync(TodoItem todo, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO Todos (
                Id, BoxId, Title, IsCompleted, IsArchived, SortOrder,
                CreatedAt, UpdatedAt, CompletedAt, ArchivedAt)
            VALUES (
                $id, $boxId, $title, $isCompleted, $isArchived, $sortOrder,
                $createdAt, $updatedAt, $completedAt, $archivedAt);
            """;
        command.Parameters.AddWithValue("$id", todo.Id.ToString());
        command.Parameters.AddWithValue("$boxId", todo.BoxId.ToString());
        command.Parameters.AddWithValue("$title", todo.Title);
        command.Parameters.AddWithValue("$isCompleted", todo.IsCompleted ? 1 : 0);
        command.Parameters.AddWithValue("$isArchived", todo.IsArchived ? 1 : 0);
        command.Parameters.AddWithValue("$sortOrder", todo.SortOrder);
        command.Parameters.AddWithValue("$createdAt", ToDb(todo.CreatedAt));
        command.Parameters.AddWithValue("$updatedAt", ToDb(todo.UpdatedAt));
        command.Parameters.AddWithValue(
            "$completedAt",
            todo.CompletedAt is null ? DBNull.Value : ToDb(todo.CompletedAt.Value));
        command.Parameters.AddWithValue(
            "$archivedAt",
            todo.ArchivedAt is null ? DBNull.Value : ToDb(todo.ArchivedAt.Value));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> ArchiveCompletedTodosAsync(
        Guid boxId,
        DateTimeOffset archivedAt,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE Todos
            SET IsArchived = 1,
                ArchivedAt = $archivedAt,
                UpdatedAt = $archivedAt
            WHERE BoxId = $boxId
              AND IsCompleted = 1
              AND IsArchived = 0;
            """;
        command.Parameters.AddWithValue("$boxId", boxId.ToString());
        command.Parameters.AddWithValue("$archivedAt", ToDb(archivedAt));

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateTodoArchiveStateAsync(
        Guid todoId,
        bool isArchived,
        DateTimeOffset? archivedAt,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE Todos
            SET IsArchived = $isArchived,
                ArchivedAt = $archivedAt,
                UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", todoId.ToString());
        command.Parameters.AddWithValue("$isArchived", isArchived ? 1 : 0);
        command.Parameters.AddWithValue(
            "$archivedAt",
            archivedAt is null ? DBNull.Value : ToDb(archivedAt.Value));
        command.Parameters.AddWithValue("$updatedAt", ToDb(updatedAt));

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Todo does not exist.");
        }
    }

    public async Task UpdateTodoCompletionAsync(
        Guid todoId,
        bool isCompleted,
        DateTimeOffset? completedAt,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE Todos
            SET IsCompleted = $isCompleted,
                CompletedAt = $completedAt,
                UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", todoId.ToString());
        command.Parameters.AddWithValue("$isCompleted", isCompleted ? 1 : 0);
        command.Parameters.AddWithValue(
            "$completedAt",
            completedAt is null ? DBNull.Value : ToDb(completedAt.Value));
        command.Parameters.AddWithValue("$updatedAt", ToDb(updatedAt));

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Todo does not exist.");
        }
    }

    public async Task UpdateTodoTitleAsync(
        Guid todoId,
        string title,
        string expectedTitle,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Todos SET Title = $title, UpdatedAt = $updatedAt
            WHERE Id = $id AND Title = $expectedTitle;
            """;
        command.Parameters.AddWithValue("$id", todoId.ToString());
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$expectedTitle", expectedTitle);
        command.Parameters.AddWithValue("$updatedAt", ToDb(updatedAt));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(Strings.Get("TheTaskWasChangedOrDeletedCancelEditingAnd"));
        }
    }

    internal async Task AddPendingFileOperationAsync(
        PendingFileOperation operation,
        CancellationToken cancellationToken = default,
        int capacity = int.MaxValue)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // Reserve the slot and the file operation together. An unfinished copy or
        // move can still become an item when the recovery journal is replayed.
        using var transaction = capacity == int.MaxValue ? null : connection.BeginTransaction();
        if (transaction is not null)
        {
            using var count = connection.CreateCommand();
            count.Transaction = transaction;
            count.CommandText = """
                SELECT COUNT(*) FROM (
                    SELECT Id FROM Items WHERE BoxId = $boxId
                    UNION
                    SELECT ItemId FROM PendingFileOperations
                    WHERE IsCompensating = 0 AND json_extract(ResultItemJson, '$.BoxId') = $boxId
                );
                """;
            count.Parameters.AddWithValue("$boxId", operation.ResultItem!.BoxId.ToString());
            if (Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken)) >= capacity)
                throw new BoxFullException();
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO PendingFileOperations
                (Id, Kind, ItemId, SourcePath, TargetPath, IsDirectory, ResultItemJson, IsCompensating)
            SELECT $id, $kind, $itemId, $sourcePath, $targetPath, $isDirectory, $resultItemJson, $isCompensating
            WHERE ($kind IN (1, 4) OR EXISTS (SELECT 1 FROM Items WHERE Id = $itemId))
              AND ($resultItemJson IS NULL OR EXISTS (
                  SELECT 1 FROM Boxes WHERE Id = json_extract($resultItemJson, '$.BoxId')
              ));
            """;
        command.Parameters.AddWithValue("$id", operation.Id.ToString());
        command.Parameters.AddWithValue("$kind", (int)operation.Kind);
        command.Parameters.AddWithValue("$itemId", operation.ItemId.ToString());
        command.Parameters.AddWithValue("$sourcePath", operation.SourcePath);
        command.Parameters.AddWithValue("$targetPath", operation.TargetPath);
        command.Parameters.AddWithValue("$isDirectory", operation.IsDirectory ? 1 : 0);
        command.Parameters.AddWithValue("$isCompensating", operation.IsCompensating ? 1 : 0);
        command.Parameters.AddWithValue(
            "$resultItemJson",
            operation.ResultItem is null ? DBNull.Value : JsonSerializer.Serialize(operation.ResultItem));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Item does not exist.");
        }
        transaction?.Commit();
    }

    internal async Task<IReadOnlyList<PendingFileOperation>> GetPendingFileOperationsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, Kind, ItemId, SourcePath, TargetPath, IsDirectory, ResultItemJson, IsCompensating
            FROM PendingFileOperations ORDER BY rowid;
            """;
        var operations = new List<PendingFileOperation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            operations.Add(new PendingFileOperation(
                Guid.Parse(reader.GetString(0)),
                (PendingFileOperationKind)reader.GetInt32(1),
                Guid.Parse(reader.GetString(2)),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5) != 0,
                reader.IsDBNull(6) ? null : JsonSerializer.Deserialize<DrawerItem>(reader.GetString(6)),
                reader.GetInt32(7) != 0));
        }

        return operations;
    }

    internal async Task RemovePendingFileOperationAsync(
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM PendingFileOperations WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", operationId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task BeginFileOperationCompensationAsync(Guid operationId)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE PendingFileOperations SET IsCompensating = 1 WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", operationId.ToString());
        if (await command.ExecuteNonQueryAsync() != 1)
        {
            throw new InvalidOperationException("Pending file operation does not exist.");
        }
    }

    internal async Task CompletePendingFileOperationAsync(
        PendingFileOperation operation,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.Parameters.AddWithValue("$id", operation.ItemId.ToString());
        switch (operation.Kind)
        {
            case PendingFileOperationKind.Import:
            case PendingFileOperationKind.Copy:
            {
                var item = operation.ResultItem
                    ?? throw new InvalidOperationException("Missing import item.");
                command.CommandText =
                    """
                    INSERT INTO Items
                        (Id, BoxId, DisplayName, ItemKind, SourcePath, StoredPath, SortOrder,
                         GridColumn, GridRow, CreatedAt, UpdatedAt)
                    VALUES
                        ($id, $boxId, $displayName, $itemKind, $sourcePath, $storedPath, $sortOrder,
                         $gridColumn, $gridRow, $createdAt, $updatedAt);
                    """;
                command.Parameters.AddWithValue("$itemKind", (int)item.ItemKind);
                command.Parameters.AddWithValue("$createdAt", ToDb(item.CreatedAt));
                AddResultItemParameters(command, item);
                break;
            }
            case PendingFileOperationKind.Move:
            case PendingFileOperationKind.Rename:
            {
                var item = operation.ResultItem
                    ?? throw new InvalidOperationException("Missing moved item.");
                command.CommandText =
                    """
                    UPDATE Items
                    SET BoxId = $boxId, DisplayName = $displayName, SourcePath = $sourcePath,
                        StoredPath = $storedPath, SortOrder = $sortOrder,
                        GridColumn = $gridColumn, GridRow = $gridRow, UpdatedAt = $updatedAt
                    WHERE Id = $id;
                    """;
                AddResultItemParameters(command, item);
                break;
            }
            case PendingFileOperationKind.Remove:
                command.CommandText = "DELETE FROM Items WHERE Id = $id;";
                break;
            default:
                throw new InvalidOperationException($"Unknown file operation: {operation.Kind}");
        }

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Item does not exist.");
        }

        var clear = connection.CreateCommand();
        clear.Transaction = (SqliteTransaction)transaction;
        clear.CommandText = "DELETE FROM PendingFileOperations WHERE Id = $id;";
        clear.Parameters.AddWithValue("$id", operation.Id.ToString());
        if (await clear.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Pending file operation does not exist.");
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static void AddResultItemParameters(SqliteCommand command, DrawerItem item)
    {
        command.Parameters.AddWithValue("$boxId", item.BoxId.ToString());
        command.Parameters.AddWithValue("$displayName", item.DisplayName);
        command.Parameters.AddWithValue("$sourcePath", (object?)item.SourcePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$storedPath", (object?)item.StoredPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$sortOrder", item.SortOrder);
        command.Parameters.AddWithValue("$gridColumn", (object?)item.GridColumn ?? DBNull.Value);
        command.Parameters.AddWithValue("$gridRow", (object?)item.GridRow ?? DBNull.Value);
        command.Parameters.AddWithValue("$updatedAt", ToDb(DateTimeOffset.UtcNow));
    }

    internal async Task<bool> RemoveMissingItemUnlessPendingAsync(
        Guid itemId,
        string storedPath,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM Items
            WHERE Id = $id AND StoredPath = $storedPath
              AND NOT EXISTS (
                  SELECT 1 FROM PendingFileOperations WHERE ItemId = $id
              );
            """;
        command.Parameters.AddWithValue("$id", itemId.ToString());
        command.Parameters.AddWithValue("$storedPath", storedPath);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task RemoveTodoAsync(Guid todoId, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Todos WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", todoId.ToString());

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Todo does not exist.");
        }
    }

    public Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
        => Settings.GetSettingAsync(key, cancellationToken);

    public Task<IReadOnlyDictionary<string, string>> GetAllSettingsAsync(CancellationToken cancellationToken = default)
        => Settings.GetAllSettingsAsync(cancellationToken);

    public Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
        => Settings.SetSettingAsync(key, value, cancellationToken);

    public Task<bool> DeleteSettingAsync(string key, CancellationToken cancellationToken = default)
        => Settings.DeleteSettingAsync(key, cancellationToken);

    public async Task<int> GetNextBoxSortOrderAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Boxes;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<int> GetNextItemSortOrderAsync(Guid boxId, CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Items WHERE BoxId = $boxId;";
        command.Parameters.AddWithValue("$boxId", boxId.ToString());
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<int> GetNextTodoSortOrderAsync(
        Guid boxId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Todos WHERE BoxId = $boxId;";
        command.Parameters.AddWithValue("$boxId", boxId.ToString());
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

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

    private static Box ReadBox(SqliteDataReader reader)
    {
        return new Box(
            Guid.Parse(reader.GetString(0)),
            reader.GetString(1),
            (BoxType)reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetInt32(4),
            FromDb(reader.GetString(5)),
            FromDb(reader.GetString(6)));
    }

    private static DrawerItem ReadItem(SqliteDataReader reader)
    {
        return new DrawerItem(
            Guid.Parse(reader.GetString(0)),
            Guid.Parse(reader.GetString(1)),
            reader.GetString(2),
            (ItemKind)reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetInt32(6),
            FromDb(reader.GetString(7)),
            FromDb(reader.GetString(8)),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.IsDBNull(10) ? null : reader.GetInt32(10));
    }

    private static TodoItem ReadTodo(SqliteDataReader reader)
    {
        return new TodoItem(
            Guid.Parse(reader.GetString(0)),
            Guid.Parse(reader.GetString(1)),
            reader.GetString(2),
            reader.GetInt32(3) != 0,
            reader.GetInt32(4),
            FromDb(reader.GetString(5)),
            FromDb(reader.GetString(6)),
            reader.IsDBNull(7) ? null : FromDb(reader.GetString(7)),
            reader.GetInt32(8) != 0,
            reader.IsDBNull(9) ? null : FromDb(reader.GetString(9)));
    }

    private static string ToDb(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("O");
    }

    private static DateTimeOffset FromDb(string value)
    {
        return DateTimeOffset.Parse(value);
    }
}
