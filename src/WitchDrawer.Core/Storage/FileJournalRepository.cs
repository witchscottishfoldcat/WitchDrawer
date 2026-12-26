using Microsoft.Data.Sqlite;
using WitchDrawer.Core.Models;
using System.Text.Json;
using static WitchDrawer.Core.Storage.StorageRecords;

namespace WitchDrawer.Core.Storage;

internal sealed class FileJournalRepository(Func<SqliteConnection> createConnection)
{
    /// <summary>
    /// Opens a connection whose only job is to stay open. SQLite checkpoints and deletes the WAL
    /// whenever the last connection closes, which dominates a batch that opens one per step.
    /// It holds no transaction, so it blocks neither writers nor migration.
    /// </summary>
    internal async Task<SqliteConnection> OpenIdleConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = createConnection();
        try
        {
            await connection.OpenAsync(cancellationToken);
            // SQLite only attaches to the WAL on the first read.
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
            await command.ExecuteScalarAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    internal Task AddPendingFileOperationAsync(
        PendingFileOperation operation,
        CancellationToken cancellationToken = default,
        int capacity = int.MaxValue)
        => ReserveAsync([operation], capacity, cancellationToken);

    // All operations in a reservation consume slots in the same destination box.
    internal async Task<int> ReserveAsync(IReadOnlyList<PendingFileOperation> operations,
        int capacity, CancellationToken cancellationToken)
    {
        var length = operations.Count;
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        // Reserve the slot and the file operation together. An unfinished copy or
        // move can still become an item when the recovery journal is replayed.
        using var transaction = capacity == int.MaxValue && length == 1 ? null : connection.BeginTransaction();
        if (capacity != int.MaxValue)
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
            count.Parameters.AddWithValue("$boxId", operations[0].ResultItem!.BoxId.ToString());
            var used = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken));
            if (used >= capacity) throw new BoxFullException();
            length = Math.Min(length, capacity - (int)used);
        }

        for (var i = 0; i < length; i++)
            await InsertIntentAsync(connection, transaction, operations[i], cancellationToken);
        transaction?.Commit();
        return length;
    }

    private static async Task InsertIntentAsync(SqliteConnection connection, SqliteTransaction? transaction,
        PendingFileOperation operation, CancellationToken cancellationToken)
    {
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
    }

    internal async Task<IReadOnlyList<PendingFileOperation>> GetPendingFileOperationsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = createConnection();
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
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM PendingFileOperations WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", operationId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task BeginFileOperationCompensationAsync(Guid operationId)
    {
        await using var connection = createConnection();
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE PendingFileOperations SET IsCompensating = 1 WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", operationId.ToString());
        if (await command.ExecuteNonQueryAsync() != 1)
        {
            throw new InvalidOperationException("Pending file operation does not exist.");
        }
    }

    internal Task CompletePendingFileOperationAsync(
        PendingFileOperation operation,
        CancellationToken cancellationToken = default)
        => CompleteBatchAsync([operation], cancellationToken);

    internal async Task CompleteBatchAsync(IReadOnlyList<PendingFileOperation> operations,
        CancellationToken cancellationToken)
    {
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        foreach (var operation in operations)
            await CompleteAsync(connection, transaction, operation, cancellationToken);
        transaction.Commit();
    }

    private static async Task CompleteAsync(SqliteConnection connection, SqliteTransaction transaction,
        PendingFileOperation operation, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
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

        using var clear = connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText = "DELETE FROM PendingFileOperations WHERE Id = $id;";
        clear.Parameters.AddWithValue("$id", operation.Id.ToString());
        if (await clear.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Pending file operation does not exist.");
        }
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
        await using var connection = createConnection();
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
}
