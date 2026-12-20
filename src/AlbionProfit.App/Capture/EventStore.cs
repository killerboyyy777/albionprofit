using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

using AlbionProfit.App.Common;

namespace AlbionProfit.App.Capture;

/// <summary>SQLite store for parsed trade and loot events.</summary>
public sealed class EventStore : IAsyncDisposable
{
    /// <summary>Grid queries return at most this many recent rows; exports need a full SQL reader.</summary>
    public const int GridRowLimit = 500;

    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public EventStore(string databasePath)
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
            CREATE TABLE IF NOT EXISTS trade_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                character TEXT NOT NULL,
                session_id TEXT NOT NULL,
                ts_ms INTEGER NOT NULL,
                kind TEXT NOT NULL,
                item_id TEXT NOT NULL,
                qty INTEGER NOT NULL,
                price INTEGER NOT NULL,
                tax INTEGER NOT NULL,
                mail_id TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS loot_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                character TEXT NOT NULL,
                session_id TEXT NOT NULL,
                ts_ms INTEGER NOT NULL,
                item_id TEXT NOT NULL,
                qty INTEGER NOT NULL,
                looter TEXT NOT NULL,
                looter_guild TEXT NOT NULL DEFAULT '',
                looter_alliance TEXT NOT NULL DEFAULT '',
                victim TEXT NOT NULL DEFAULT '',
                victim_guild TEXT NOT NULL DEFAULT '',
                victim_alliance TEXT NOT NULL DEFAULT '',
                is_group INTEGER NOT NULL DEFAULT 0,
                value REAL NOT NULL DEFAULT 0,
                fingerprint TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_loot_fingerprint ON loot_events(fingerprint, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_trade_character ON trade_events(character, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_trade_session_ts ON trade_events(session_id, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_trade_ts ON trade_events(ts_ms);
            CREATE INDEX IF NOT EXISTS ix_loot_ts ON loot_events(ts_ms);
            """;
        create.ExecuteNonQuery();
    }

    public async Task AddTradeAsync(TradeEvent trade, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO trade_events(character, session_id, ts_ms, kind, item_id, qty, price, tax, mail_id)
                VALUES ($character, $session, $ts, $kind, $item, $qty, $price, $tax, $mail);
                """;
            command.Parameters.AddWithValue("$character", trade.Character);
            command.Parameters.AddWithValue("$session", trade.SessionId);
            command.Parameters.AddWithValue("$ts", trade.Timestamp.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$kind", trade.Kind);
            command.Parameters.AddWithValue("$item", trade.ItemId);
            command.Parameters.AddWithValue("$qty", trade.Quantity);
            command.Parameters.AddWithValue("$price", trade.PricePerUnit);
            command.Parameters.AddWithValue("$tax", trade.Tax);
            command.Parameters.AddWithValue("$mail", trade.MailId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TradeEvent>> QueryTradesAsync(
        string? character = null, string? session = null, int? year = null, int? month = null,
        CancellationToken cancellationToken = default, int limit = GridRowLimit)
    {
        var conditions = new List<string>();
        var parameters = new List<(string, object)>();
        if (character is not null) { conditions.Add("character = $character"); parameters.Add(("$character", character)); }
        if (session is not null) { conditions.Add("session_id = $session"); parameters.Add(("$session", session)); }
        if (year.HasValue)
        {
            var start = new DateTimeOffset(year.Value, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var end = new DateTimeOffset(year.Value + 1, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            conditions.Add("ts_ms >= $start AND ts_ms < $end");
            parameters.Add(("$start", start)); parameters.Add(("$end", end));
        }
        if (month.HasValue && year.HasValue)
        {
            var start = new DateTimeOffset(year.Value, month.Value, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var end = (month == 12
                ? new DateTimeOffset(year.Value + 1, 1, 1, 0, 0, 0, TimeSpan.Zero)
                : new DateTimeOffset(year.Value, month.Value + 1, 1, 0, 0, 0, TimeSpan.Zero)).ToUnixTimeMilliseconds();
            conditions.Add("ts_ms >= $mstart AND ts_ms < $mend");
            parameters.Add(("$mstart", (object)start)); parameters.Add(("$mend", (object)end));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT character, session_id, ts_ms, kind, item_id, qty, price, tax, mail_id FROM trade_events
                """ + (conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "") + " ORDER BY ts_ms DESC LIMIT " + (limit > 0 ? limit.ToString(CultureInfo.InvariantCulture) : "-1");
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            var result = new List<TradeEvent>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                result.Add(new TradeEvent(reader.GetString(0), reader.GetString(1),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), reader.GetString(3),
                    reader.GetString(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetString(8)));
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> HasRecentLootAsync(string fingerprint, DateTimeOffset since,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM loot_events WHERE fingerprint = $f AND ts_ms >= $since LIMIT 1";
            command.Parameters.AddWithValue("$f", fingerprint);
            command.Parameters.AddWithValue("$since", since.ToUnixTimeMilliseconds());
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> AddLootAsync(LootEvent loot, string fingerprint, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Check and insert under one gate with a sliding 120-second window.
            await using var check = _connection.CreateCommand();
            check.CommandText = """
                SELECT 1 FROM loot_events
                WHERE fingerprint = $fp AND ts_ms BETWEEN $from AND $to LIMIT 1;
                """;
            check.Parameters.AddWithValue("$fp", fingerprint);
            check.Parameters.AddWithValue("$from", loot.Timestamp.AddSeconds(-120).ToUnixTimeMilliseconds());
            check.Parameters.AddWithValue("$to", loot.Timestamp.AddSeconds(120).ToUnixTimeMilliseconds());
            if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null) return false;

            await using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO loot_events(character, session_id, ts_ms, item_id, qty, looter, looter_guild,
                    looter_alliance, victim, victim_guild, victim_alliance, is_group, value, fingerprint)
                VALUES ($character, $session, $ts, $item, $qty, $looter, $lg, $la,
                    $victim, $vg, $va, $group, $value, $fp);
                """;
            command.Parameters.AddWithValue("$character", loot.Character);
            command.Parameters.AddWithValue("$session", loot.SessionId);
            command.Parameters.AddWithValue("$ts", loot.Timestamp.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$item", loot.ItemId);
            command.Parameters.AddWithValue("$qty", loot.Quantity);
            command.Parameters.AddWithValue("$looter", loot.LooterName);
            command.Parameters.AddWithValue("$lg", loot.LooterGuild);
            command.Parameters.AddWithValue("$la", loot.LooterAlliance);
            command.Parameters.AddWithValue("$victim", loot.VictimName);
            command.Parameters.AddWithValue("$vg", loot.VictimGuild);
            command.Parameters.AddWithValue("$va", loot.VictimAlliance);
            command.Parameters.AddWithValue("$group", loot.IsGroupLoot ? 1 : 0);
            command.Parameters.AddWithValue("$value", loot.Value);
            command.Parameters.AddWithValue("$fp", fingerprint);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<LootEvent>> QueryLootsAsync(
        string? character = null, string? session = null, string? itemPrefix = null,
        CancellationToken cancellationToken = default, int limit = GridRowLimit)
    {
        var conditions = new List<string>();
        var parameters = new List<(string, object)>();
        if (character is not null) { conditions.Add("character = $character"); parameters.Add(("$character", character)); }
        if (session is not null) { conditions.Add("session_id = $session"); parameters.Add(("$session", session)); }
        if (itemPrefix is not null) { conditions.Add("item_id LIKE $item"); parameters.Add(("$item", itemPrefix + "%")); }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT character, session_id, ts_ms, item_id, qty, looter, looter_guild, looter_alliance,
                       victim, victim_guild, victim_alliance, is_group, value FROM loot_events
                """ + (conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "") + " ORDER BY ts_ms DESC LIMIT " + (limit > 0 ? limit.ToString(CultureInfo.InvariantCulture) : "-1");
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            var result = new List<LootEvent>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                result.Add(new LootEvent(reader.GetString(0), reader.GetString(1),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), reader.GetString(3),
                    reader.GetInt64(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                    reader.GetString(8), reader.GetString(9), reader.GetString(10),
                    reader.GetInt64(11) != 0, reader.GetDouble(12)));
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Exports the full, filtered loot history from SQL and returns the row count.</summary>
    public async Task<int> ExportLootsCsvAsync(string path, string? character = null, string? session = null,
        string? itemPrefix = null, CancellationToken cancellationToken = default)
    {
        var loots = await QueryLootsAsync(character, session, itemPrefix, cancellationToken, limit: 0)
            .ConfigureAwait(false);
        await ExportLootsCsvAsync(path, loots, cancellationToken).ConfigureAwait(false);
        return loots.Count;
    }

    public async Task ExportLootsCsvAsync(string path, IReadOnlyList<LootEvent> loots,
        CancellationToken cancellationToken = default)
    {
        await using var writer = new StreamWriter(path, false, Encoding.UTF8);
        await writer.WriteLineAsync("timestamp_utc,character,session,item,qty,looter,looter_guild,looter_alliance,victim,victim_guild,victim_alliance,group,value");
        foreach (var loot in loots)
        {
            await writer.WriteLineAsync(string.Join(",", new[]
            {
                loot.Timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                CsvOut.Quote(loot.Character), CsvOut.Quote(loot.SessionId), CsvOut.Quote(loot.ItemId),
                loot.Quantity.ToString(CultureInfo.InvariantCulture),
                CsvOut.Quote(loot.LooterName), CsvOut.Quote(loot.LooterGuild), CsvOut.Quote(loot.LooterAlliance),
                CsvOut.Quote(loot.VictimName), CsvOut.Quote(loot.VictimGuild), CsvOut.Quote(loot.VictimAlliance),
                loot.IsGroupLoot ? "1" : "0", loot.Value.ToString("R", CultureInfo.InvariantCulture)
            }));
        }
    }

    

    /// <summary>Deletes captured events older than the cutoff. Call under retention policy.</summary>
    public async Task<int> PruneAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                DELETE FROM trade_events WHERE ts_ms < $cutoff;
                DELETE FROM loot_events WHERE ts_ms < $cutoff;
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
