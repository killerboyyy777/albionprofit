using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

using AlbionProfit.App.Common;

namespace AlbionProfit.App.Capture;

/// <summary>SQLite store for storage changes and gathering records.</summary>
public sealed class HistoryStore : IAsyncDisposable
{
    /// <summary>Grid queries return at most this many recent rows; exports need a full SQL reader.</summary>
    public const int GridRowLimit = 500;

    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public HistoryStore(string databasePath)
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        }.ToString());
        _connection.Open();
        if (!string.Equals(databasePath, ":memory:", StringComparison.Ordinal))
        {
            using var pragma = _connection.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }
        using var create = _connection.CreateCommand();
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

    public async Task AddStorageAsync(StorageChange change, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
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
            _gate.Release();
        }
    }

    public async Task<long> GetBalanceAsync(string character, string itemId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT COALESCE(SUM(delta), 0) FROM storage_changes WHERE character = $character AND item_id = $item;
                """;
            command.Parameters.AddWithValue("$character", character);
            command.Parameters.AddWithValue("$item", itemId);
            return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<StorageChange>> QueryStorageAsync(
        string? character = null, string? container = null, string? city = null, string? item = null,
        CancellationToken cancellationToken = default, int limit = GridRowLimit)
    {
        var conditions = new List<string>();
        var parameters = new List<(string, object)>();
        if (character is not null) { conditions.Add("character = $character"); parameters.Add(("$character", character)); }
        if (container is not null) { conditions.Add("container = $container"); parameters.Add(("$container", container)); }
        if (city is not null) { conditions.Add("city = $city"); parameters.Add(("$city", city)); }
        if (item is not null) { conditions.Add("item_id LIKE $item"); parameters.Add(("$item", item + "%")); }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT character, session_id, ts_ms, container, city, item_id, delta, balance FROM storage_changes
                """ + (conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "") + " ORDER BY ts_ms DESC LIMIT " + (limit > 0 ? limit.ToString(CultureInfo.InvariantCulture) : "-1");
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
            _gate.Release();
        }
    }

    public async Task AddGatheringAsync(GatheringRecord record, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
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
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<GatheringRecord>> QueryGatheringAsync(
        string? character = null, string? session = null, int? tier = null, string? item = null,
        DateTimeOffset? since = null, CancellationToken cancellationToken = default, int limit = GridRowLimit)
    {
        var conditions = new List<string>();
        var parameters = new List<(string, object)>();
        if (character is not null) { conditions.Add("character = $character"); parameters.Add(("$character", character)); }
        if (session is not null) { conditions.Add("session_id = $session"); parameters.Add(("$session", session)); }
        if (tier.HasValue) { conditions.Add("tier = $tier"); parameters.Add(("$tier", tier.Value)); }
        if (item is not null) { conditions.Add("item_id LIKE $item"); parameters.Add(("$item", item + "%")); }
        if (since.HasValue) { conditions.Add("ts_ms >= $since"); parameters.Add(("$since", since.Value.ToUnixTimeMilliseconds())); }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT character, session_id, ts_ms, item_id, tier, enchant, qty, zone, value FROM gathering_records
                """ + (conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "") + " ORDER BY ts_ms DESC LIMIT " + (limit > 0 ? limit.ToString(CultureInfo.InvariantCulture) : "-1");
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
            _gate.Release();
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
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                DELETE FROM storage_changes WHERE ts_ms < $cutoff;
                DELETE FROM gathering_records WHERE ts_ms < $cutoff;
                """;
            command.Parameters.AddWithValue("$cutoff", cutoff.ToUnixTimeMilliseconds());
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        _connection.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
