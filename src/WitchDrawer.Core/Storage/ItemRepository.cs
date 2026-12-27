using WitchDrawer.Core.Localization;
using Microsoft.Data.Sqlite;
using WitchDrawer.Core.Models;
using System.Text.Json;
using static WitchDrawer.Core.Storage.StorageRecords;

namespace WitchDrawer.Core.Storage;

internal sealed class ItemRepository(Func<SqliteConnection> createConnection)
{
    public Task<IReadOnlyList<DrawerItem>> GetItemsAsync(Guid? boxId = null, CancellationToken cancellationToken = default)
        => ReadItemsAsync(boxId, null, cancellationToken);

    internal Task<IReadOnlyList<DrawerItem>> GetItemsForBoxesAsync(IReadOnlyCollection<Guid> boxIds,
        CancellationToken cancellationToken)
        => ReadItemsAsync(null, JsonSerializer.Serialize(boxIds), cancellationToken);

    private async Task<IReadOnlyList<DrawerItem>> ReadItemsAsync(Guid? boxId, string? boxIds,
        CancellationToken cancellationToken)
    {
        await using var connection = createConnection();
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

    internal async Task<List<(Guid Id, Guid BoxId, string StoredPath)>> GetPathRepairCandidatesAsync(
        IReadOnlyDictionary<Guid, string> roots, CancellationToken cancellationToken)
    {
        var candidates = new List<(Guid, Guid, string)>();
        if (roots.Count == 0) return candidates;
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        // Scan Items in physical order once. Seeking through IX_Items_BoxId
        // for every box re-reads pages when imports are interleaved.
        // Group the unique dictionary entries to prevent flattening and scanning
        // json_each for every item. SQLite before 3.35 cannot parse AS MATERIALIZED.
        // Only skip exact, direct children. Nested paths and alternate spellings
        // still pass through the normal path comparison and existence checks.
        command.CommandText = """
            WITH roots AS (
                SELECT key, value, length(value) AS len FROM json_each($roots)
                GROUP BY key, value
            )
            SELECT i.Id, i.BoxId, i.StoredPath
            FROM Items AS i CROSS JOIN roots AS r ON i.BoxId = r.key
            WHERE i.StoredPath IS NOT NULL AND (
                substr(i.StoredPath, 1, r.len) <> r.value
                OR instr(substr(i.StoredPath, r.len + 1), '\') > 0
                OR instr(substr(i.StoredPath, r.len + 1), '/') > 0);
            """;
        command.Parameters.AddWithValue("$roots", JsonSerializer.Serialize(roots));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            candidates.Add((Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2)));
        return candidates;
    }

    internal async Task<(int Total, IReadOnlyList<DrawerItem> Items)> ReadQuickPageAsync(
        string query, int limit, CancellationToken cancellationToken)
    {
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM Items;";
        var total = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        // Small collections stay available for synchronous filtering. For larger
        // collections scan only until the first page matches, without parsing other rows.
        var search = total > limit && query.Length > 0;
        // SQLite LIKE folds ASCII only. Use it to prune candidates for ASCII
        // and CJK literals, then preserve OrdinalIgnoreCase and shortcut semantics.
        var filter = "";
        if (search && query.Length <= 1024 && query.All(c => c is > '\0' and <= '\x7f' or >= '\u4e00' and <= '\u9fff'))
        {
            filter = """
                WHERE i.DisplayName LIKE $like ESCAPE '\'
                   OR COALESCE(i.StoredPath, i.SourcePath) LIKE $like ESCAPE '\'
                   OR b.Name LIKE $like ESCAPE '\'
                """;
            command.Parameters.AddWithValue("$like", $"%{SearchRepository.EscapeLikePattern(query)}%");
        }
        command.CommandText = $"""
            SELECT i.Id, i.BoxId, i.DisplayName, i.ItemKind, i.SourcePath, i.StoredPath, i.SortOrder,
                   i.CreatedAt, i.UpdatedAt, i.GridColumn, i.GridRow{(search ? ", b.Name" : "")}
            FROM Items i {(search ? "JOIN Boxes b ON b.Id = i.BoxId" : "")}
            {filter}
            ORDER BY COALESCE(i.GridRow, 1000000), COALESCE(i.GridColumn, 1000000), i.SortOrder, i.DisplayName
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", search ? -1 : limit);
        var items = new List<DrawerItem>(Math.Min(total, limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (items.Count < limit && await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!search || MatchesQuickQuery(reader, query)) items.Add(ReadItem(reader));
        }
        return (total, items);
    }

    private static bool MatchesQuickQuery(SqliteDataReader reader, string query)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var name = reader.GetString(2);
        var display = name.EndsWith(".lnk", comparison) ? name.AsSpan(..^4) : name.AsSpan();
        var pathColumn = reader.IsDBNull(5) ? 4 : 5;
        return display.Contains(query, comparison)
            || (!reader.IsDBNull(pathColumn) && reader.GetString(pathColumn).Contains(query, comparison))
            || reader.GetString(11).Contains(query, comparison);
    }

    internal async IAsyncEnumerable<string> ReadStoredPathsAsync(Guid boxId, Guid? exceptItemId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await using var connection = createConnection();
        await connection.OpenAsync(token);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT StoredPath FROM Items
            WHERE BoxId = $boxId AND StoredPath IS NOT NULL AND ($except IS NULL OR Id <> $except);
            """;
        command.Parameters.AddWithValue("$boxId", boxId.ToString());
        command.Parameters.AddWithValue("$except", (object?)exceptItemId?.ToString() ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) yield return reader.GetString(0);
    }

    public async Task<DrawerItem?> GetItemAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        await using var connection = createConnection();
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

    public Task AddItemAsync(DrawerItem item, CancellationToken cancellationToken = default)
        => AddItemsAsync([item], cancellationToken);

    // 映射引用不经过文件操作日志。必须在写入及列表移位的同一事务内复核剩余容量。
    private static async Task EnsureMappingCapacityAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid boxId, int capacity, int incoming, CancellationToken cancellationToken)
    {
        using var count = connection.CreateCommand();
        count.Transaction = transaction;
        count.CommandText = "SELECT COUNT(*) FROM Items WHERE BoxId = $boxId;";
        count.Parameters.AddWithValue("$boxId", boxId.ToString());
        var used = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken));
        if (used + incoming > capacity) throw new BoxFullException();
    }

    internal async Task AddItemsAsync(IReadOnlyList<DrawerItem> items, CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, (int GridColumn, int GridRow)>? shifts = null, int capacity = int.MaxValue)
    {
        if (items.Count == 0) return;
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        using var transaction = items.Count > 1 || shifts is { Count: > 0 } || capacity != int.MaxValue
            ? connection.BeginTransaction() : null;
        if (capacity != int.MaxValue)
            await EnsureMappingCapacityAsync(connection, transaction!, items[0].BoxId, capacity, items.Count, cancellationToken);
        if (shifts is { Count: > 0 })
            await UpdatePositionsAsync(connection, transaction!, shifts, items[0].BoxId, cancellationToken);
        foreach (var item in items)
            await InsertItemAsync(connection, transaction, item, cancellationToken);
        transaction?.Commit();
    }

    private static async Task InsertItemAsync(SqliteConnection connection, SqliteTransaction? transaction,
        DrawerItem item, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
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
        await using var connection = createConnection();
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
        CancellationToken cancellationToken = default,
        Guid? expectedBoxId = null)
    {
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE Items
            SET GridColumn = $gridColumn,
                GridRow = $gridRow,
                UpdatedAt = $updatedAt
            WHERE Id = $id AND ($expectedBoxId IS NULL OR BoxId = $expectedBoxId);
            """;
        command.Parameters.AddWithValue("$expectedBoxId", (object?)expectedBoxId?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", itemId.ToString());
        command.Parameters.AddWithValue("$gridColumn", (object?)gridColumn ?? DBNull.Value);
        command.Parameters.AddWithValue("$gridRow", (object?)gridRow ?? DBNull.Value);
        command.Parameters.AddWithValue("$updatedAt", ToDb(DateTimeOffset.UtcNow));

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(Strings.Get("TheFileMovedToAnotherBoxRefreshAndTry"));
        }
    }

    public async Task UpdateItemGridPositionsAsync(
        IReadOnlyDictionary<Guid, (int GridColumn, int GridRow)> positions,
        CancellationToken cancellationToken = default,
        Guid? expectedBoxId = null)
    {
        ArgumentNullException.ThrowIfNull(positions);
        if (positions.Count == 0)
        {
            return;
        }

        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await UpdatePositionsAsync(connection, transaction, positions, expectedBoxId, cancellationToken);
        transaction.Commit();
    }

    private static async Task UpdatePositionsAsync(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyDictionary<Guid, (int GridColumn, int GridRow)> positions, Guid? expectedBoxId,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE Items
            SET GridColumn = $gridColumn,
                GridRow = $gridRow,
                UpdatedAt = $updatedAt
            WHERE Id = $id AND ($expectedBoxId IS NULL OR BoxId = $expectedBoxId);
            """;
        command.Parameters.AddWithValue("$expectedBoxId", (object?)expectedBoxId?.ToString() ?? DBNull.Value);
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
                throw new InvalidOperationException(Strings.Get("TheFileMovedToAnotherBoxRefreshAndTry"));
            }
        }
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
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<Guid, (int GridColumn, int GridRow)>? shifts = null,
        int capacity = int.MaxValue)
    {
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        using var transaction = shifts is { Count: > 0 } || capacity != int.MaxValue
            ? connection.BeginTransaction() : null;
        if (capacity != int.MaxValue)
            await EnsureMappingCapacityAsync(connection, transaction!, targetBoxId, capacity, 1, cancellationToken);
        if (shifts is { Count: > 0 })
            await UpdatePositionsAsync(connection, transaction!, shifts, targetBoxId, cancellationToken);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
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
        transaction?.Commit();
    }

    public async Task RemoveItemAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Items WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", itemId.ToString());

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Item does not exist.");
        }
    }

    public async Task<int> GetNextItemSortOrderAsync(Guid boxId, CancellationToken cancellationToken = default)
    {
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Items WHERE BoxId = $boxId;";
        command.Parameters.AddWithValue("$boxId", boxId.ToString());
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }
}
