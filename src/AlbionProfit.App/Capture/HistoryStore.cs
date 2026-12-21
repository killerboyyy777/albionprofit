using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

using AlbionProfit.App.Common;

namespace AlbionProfit.App.Capture;

/// <summary>Whole-set storage counts and newest balance computed in SQL.</summary>
public sealed record StorageTotals(long Changes, long LatestBalance);

/// <summary>SQLite store for storage changes and gathering records.</summary>
public sealed class HistoryStore : IAsyncDisposable
{
    /// <summary>Grid queries return at most this many recent rows; exports need a full SQL reader.</summary>
    public const int GridRowLimit = 500;

    private readonly SqliteDatabase _db;
    private Func<string, string, long>? _balanceFallback;

    /// <param name="balanceFallback">
    /// Optional (character, itemId) -> authoritative balance. Used only when no history
    /// row remains for that character/item, e.g. after age-based retention pruned them.
    /// </param>
    public HistoryStore(string databasePath, Func<string, string, long>? balanceFallback = null)
    {
        _balanceFallback = balanceFallback;
        _db = new SqliteDatabase(databasePath, SqlitePragmaMode.WalNormal);
        using var create = _db.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS storage_changes (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                character TEXT NOT NULL,
                session_id TEXT NOT NULL,
                ts_ms INTEGER NOT NULL,
                container TEXT NOT NULL,
                city TEXT NOT NULL DEFAULT '',
                item_id TEXT NOT NULL,
                delta INTEGER NOT NULL,
                balance INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS gathering_records (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                character TEXT NOT NULL,
                session_id TEXT NOT NULL,
                ts_ms INTEGER NOT NULL,
                item_id TEXT NOT NULL,
                tier INTEGER NOT NULL,
                enchant INTEGER NOT NULL DEFAULT 0,
                qty INTEGER NOT NULL,
                zone TEXT NOT NULL DEFAULT '',
                value REAL NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_storage_item ON storage_changes(character, item_id, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_gather_character ON gathering_records(character, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_storage_session_ts ON storage_changes(session_id, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_storage_ts ON storage_changes(ts_ms);
            CREATE INDEX IF NOT EXISTS ix_gather_session_ts ON gathering_records(session_id, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_gather_ts ON gathering_records(ts_ms);
            """;
        create.ExecuteNonQuery();
    }

    /// <summary>
    /// Optional (character, itemId) -> authoritative balance lookup, wired by the app
    /// from the character's MaterialsOnHand. Consulted only when no history row remains.
    /// </summary>
    public Func<string, string, long>? BalanceFallback
    {
        get => _balanceFallback;
        set => _balanceFallback = value;
    }

    /// <summary>Filters shared by the grid query and the SQL summary so the on-screen
    /// totals always describe exactly the same filtered set as the visible rows.</summary>
    private static (List<string> Conditions, List<(string Name, object Value)> Parameters) BuildStorageWhere(
        string? character, string? container, string? city, string? item)
    {
        var conditions = new List<string>();
        var parameters = new List<(string, object)>();
        if (character is not null) { conditions.Add("character = $character"); parameters.Add(("$character", character)); }
        if (container is not null) { conditions.Add("container = $container"); parameters.Add(("$container", container)); }
        if (city is not null) { conditions.Add("city = $city"); parameters.Add(("$city", city)); }
        if (item is not null) { conditions.Add("item_id LIKE $item"); parameters.Add(("$item", item + "%")); }
        return (conditions, parameters);
    }

    private static (List<string> Conditions, List<(string Name, object Value)> Parameters) BuildGatheringWhere(
        string? character, string? session, int? tier, string? item, DateTimeOffset? since)
    {
        var conditions = new List<string>();
        var parameters = new List<(string, object)>();
        if (character is not null) { conditions.Add("character = $character"); parameters.Add(("$character", character)); }
        if (session is not null) { conditions.Add("session_id = $session"); parameters.Add(("$session", session)); }
        if (tier.HasValue) { conditions.Add("tier = $tier"); parameters.Add(("$tier", tier.Value)); }
        if (item is not null) { conditions.Add("item_id LIKE $item"); parameters.Add(("$item", item + "%")); }
        if (since.HasValue) { conditions.Add("ts_ms >= $since"); parameters.Add(("$since", since.Value.ToUnixTimeMilliseconds())); }
        return (conditions, parameters);
    }

    private static string WhereClause(List<string> conditions) =>
        conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "";

    public async Task AddStorageAsync(StorageChange change, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                INSERT INTO storage_changes(character, session_id, ts_ms, container, city, item_id, delta, balance)
                VALUES ($character, $session, $ts, $container, $city, $item, $delta, $balance);
                """;
            command.Parameters.AddWithValue("$character", change.Character);
            command.Parameters.AddWithValue("$session", change.SessionId);
            command.Parameters.AddWithValue("$ts", change.Timestamp.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$container", change.Container);
            command.Parameters.AddWithValue("$city", change.City);
            command.Parameters.AddWithValue("$item", change.ItemId);
            command.Parameters.AddWithValue("$delta", change.Delta);
            command.Parameters.AddWithValue("$balance", change.Balance);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<long> GetBalanceAsync(string character, string itemId, CancellationToken cancellationToken = default)
    {
        long? stored = null;
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                -- Use the last recorded balance: summing deltas is wrong once old
                -- rows have been pruned by retention. A missing row is distinguishable
                -- from a stored zero so the caller can fall back to MaterialsOnHand.
                SELECT balance FROM storage_changes
                WHERE character = $character AND item_id = $item
                ORDER BY ts_ms DESC, id DESC LIMIT 1;
                """;
            command.Parameters.AddWithValue("$character", character);
            command.Parameters.AddWithValue("$item", itemId);
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (result is not null && result is not DBNull) stored = (long)result;
        }
        finally
        {
            _db.Gate.Release();
        }

        if (stored.HasValue) return stored.Value;
        return _balanceFallback?.Invoke(character, itemId) ?? 0;
    }

    public async Task<IReadOnlyList<StorageChange>> QueryStorageAsync(
        string? character = null, string? container = null, string? city = null, string? item = null,
        CancellationToken cancellationToken = default, int limit = GridRowLimit)
    {
        var (conditions, parameters) = BuildStorageWhere(character, container, city, item);

        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                SELECT character, session_id, ts_ms, container, city, item_id, delta, balance FROM storage_changes
                """ + WhereClause(conditions) + " ORDER BY ts_ms DESC LIMIT " + (limit > 0 ? limit.ToString(CultureInfo.InvariantCulture) : "-1");
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            var result = new List<StorageChange>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                result.Add(new StorageChange(reader.GetString(0), reader.GetString(1),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.GetInt64(6), reader.GetInt64(7)));
            return result;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    /// <summary>
    /// Oldest timestamp across every retention-managed table in this store, read with
    /// a single MIN aggregate and no row materialisation. Null means the store is empty.
    /// </summary>
    public async Task<DateTimeOffset?> OldestTimestampAsync(CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                SELECT MIN(m) FROM (
                    SELECT MIN(ts_ms) AS m FROM storage_changes
                    UNION ALL
                    SELECT MIN(ts_ms) AS m FROM gathering_records
                );
                """;
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return result is null || result is DBNull
                ? null
                : DateTimeOffset.FromUnixTimeMilliseconds((long)result);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    /// <summary>
    /// Counts and newest balance for the full filtered set in one SQL query. The
    /// balance subquery uses the same ORDER BY as the grid so the displayed value
    /// stays identical to the first row of the unlimited export.
    /// </summary>
    public async Task<StorageTotals> GetStorageTotalsAsync(
        string? character = null, string? container = null, string? city = null, string? item = null,
        CancellationToken cancellationToken = default)
    {
        var (conditions, parameters) = BuildStorageWhere(character, container, city, item);
        var where = WhereClause(conditions);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = $"""
                SELECT COUNT(*),
                       (SELECT balance FROM storage_changes{where} ORDER BY ts_ms DESC LIMIT 1)
                FROM storage_changes{where};
                """;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return new StorageTotals(0, 0);
            var balance = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                ? 0 : reader.GetInt64(1);
            return new StorageTotals(reader.GetInt64(0), balance);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task AddGatheringAsync(GatheringRecord record, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                INSERT INTO gathering_records(character, session_id, ts_ms, item_id, tier, enchant, qty, zone, value)
                VALUES ($character, $session, $ts, $item, $tier, $enchant, $qty, $zone, $value);
                """;
            command.Parameters.AddWithValue("$character", record.Character);
            command.Parameters.AddWithValue("$session", record.SessionId);
            command.Parameters.AddWithValue("$ts", record.Timestamp.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$item", record.ResourceId);
            command.Parameters.AddWithValue("$tier", record.Tier);
            command.Parameters.AddWithValue("$enchant", record.Enchantment);
            command.Parameters.AddWithValue("$qty", record.Quantity);
            command.Parameters.AddWithValue("$zone", record.Zone);
            command.Parameters.AddWithValue("$value", record.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<GatheringRecord>> QueryGatheringAsync(
        string? character = null, string? session = null, int? tier = null, string? item = null,
        DateTimeOffset? since = null, CancellationToken cancellationToken = default, int limit = GridRowLimit)
    {
        var (conditions, parameters) = BuildGatheringWhere(character, session, tier, item, since);

        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                SELECT character, session_id, ts_ms, item_id, tier, enchant, qty, zone, value FROM gathering_records
                """ + WhereClause(conditions) + " ORDER BY ts_ms DESC LIMIT " + (limit > 0 ? limit.ToString(CultureInfo.InvariantCulture) : "-1");
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            var result = new List<GatheringRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                result.Add(new GatheringRecord(reader.GetString(0), reader.GetString(1),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), reader.GetString(3),
                    reader.GetInt32(4), reader.GetInt32(5), reader.GetInt64(6), reader.GetString(7),
                    reader.GetDouble(8)));
            return result;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    /// <summary>Exports the full, filtered storage history from SQL and returns the row count.</summary>
    public async Task<int> ExportStorageCsvAsync(string path, string? character = null, string? container = null,
        string? city = null, string? item = null, CancellationToken cancellationToken = default)
    {
        var rows = await QueryStorageAsync(character, container, city, item, cancellationToken, limit: 0)
            .ConfigureAwait(false);
        await ExportStorageCsvAsync(path, rows, cancellationToken).ConfigureAwait(false);
        return rows.Count;
    }

    public async Task ExportStorageCsvAsync(string path, IReadOnlyList<StorageChange> rows,
        CancellationToken cancellationToken = default)
    {
        await using var writer = new StreamWriter(path, false, Encoding.UTF8);
        await writer.WriteLineAsync("timestamp_utc,character,session,container,city,item,delta,balance");
        foreach (var row in rows)
            await writer.WriteLineAsync(string.Join(",", new[]
            {
                row.Timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                CsvOut.Quote(row.Character), CsvOut.Quote(row.SessionId), CsvOut.Quote(row.Container),
                CsvOut.Quote(row.City), CsvOut.Quote(row.ItemId),
                row.Delta.ToString(CultureInfo.InvariantCulture), row.Balance.ToString(CultureInfo.InvariantCulture)
            }));
    }

    /// <summary>Deletes storage/gathering history older than the cutoff.</summary>
    public async Task<int> PruneAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                DELETE FROM storage_changes WHERE ts_ms < $cutoff;
                DELETE FROM gathering_records WHERE ts_ms < $cutoff;
                """;
            command.Parameters.AddWithValue("$cutoff", cutoff.ToUnixTimeMilliseconds());
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();
}
