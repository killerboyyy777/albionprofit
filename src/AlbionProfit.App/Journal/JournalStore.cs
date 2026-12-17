using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Journal;

/// <summary>
/// Durable journal. Entries carry their own UTC timestamps; session/month/year/all-time
/// totals live in indexed pre-aggregated buckets. Adding an entry updates the four buckets
/// in the same transaction, so the period switcher reads a couple of rows instead of
/// scanning history. Deletes rebuild the buckets from entries.
/// </summary>
public sealed class JournalStore : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JournalStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("A database path is required.", nameof(databasePath));

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();

        if (!string.Equals(databasePath, ":memory:", StringComparison.Ordinal))
        {
            using var pragma = _connection.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }

        using var create = _connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS journal_entries (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_ms       INTEGER NOT NULL,
                ts_iso      TEXT NOT NULL,
                session_id  TEXT NOT NULL,
                year        INTEGER NOT NULL,
                month       INTEGER NOT NULL,
                module      TEXT NOT NULL,
                item_id     TEXT NOT NULL DEFAULT '',
                basis       TEXT NOT NULL CHECK (basis IN ('Realized', 'Projected')),
                quantity    REAL NOT NULL DEFAULT 0,
                revenue     REAL NOT NULL DEFAULT 0,
                cost        REAL NOT NULL DEFAULT 0,
                profit      REAL NOT NULL,
                note        TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS ix_journal_ts ON journal_entries(ts_ms);
            CREATE INDEX IF NOT EXISTS ix_journal_session_ts ON journal_entries(session_id, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_journal_month_basis ON journal_entries(year, month, basis);
            CREATE INDEX IF NOT EXISTS ix_journal_basis_ts ON journal_entries(basis, ts_ms);

            CREATE TABLE IF NOT EXISTS journal_period_totals (
                period        TEXT NOT NULL,
                period_key    TEXT NOT NULL,
                basis         TEXT NOT NULL,
                entries       INTEGER NOT NULL,
                profit        REAL NOT NULL,
                revenue       REAL NOT NULL,
                cost          REAL NOT NULL,
                updated_ts_ms INTEGER NOT NULL,
                PRIMARY KEY (period, period_key, basis)
            );
            """;
        create.ExecuteNonQuery();
        RebuildBuckets();
    }

    public async Task<long> AddAsync(NewJournalEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.SessionId)) throw new ArgumentException("A session id is required.", nameof(entry));

        var utc = entry.Timestamp.ToUniversalTime();
        var timestampMs = utc.ToUnixTimeMilliseconds();
        var iso = utc.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
        var basis = entry.Basis.ToString();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _connection.BeginTransaction();

            await using var insert = _connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO journal_entries
                    (ts_ms, ts_iso, session_id, year, month, module, item_id, basis, quantity, revenue, cost, profit, note)
                VALUES
                    ($ts, $iso, $session, $year, $month, $module, $item, $basis, $qty, $revenue, $cost, $profit, $note);
                """;
            insert.Parameters.AddWithValue("$ts", timestampMs);
            insert.Parameters.AddWithValue("$iso", iso);
            insert.Parameters.AddWithValue("$session", entry.SessionId);
            insert.Parameters.AddWithValue("$year", utc.Year);
            insert.Parameters.AddWithValue("$month", utc.Month);
            insert.Parameters.AddWithValue("$module", entry.Module);
            insert.Parameters.AddWithValue("$item", entry.ItemId ?? "");
            insert.Parameters.AddWithValue("$basis", basis);
            insert.Parameters.AddWithValue("$qty", entry.Quantity);
            insert.Parameters.AddWithValue("$revenue", entry.Revenue);
            insert.Parameters.AddWithValue("$cost", entry.Cost);
            insert.Parameters.AddWithValue("$profit", entry.Profit);
            insert.Parameters.AddWithValue("$note", entry.Note ?? "");
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await using var idCommand = _connection.CreateCommand();
            idCommand.Transaction = transaction;
            idCommand.CommandText = "SELECT last_insert_rowid()";
            var id = (long)(await idCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;

            foreach (var (period, key) in KeysFor(utc, entry.SessionId))
                await UpsertBucketAsync(transaction, period, key, basis, entry.Profit, entry.Revenue, entry.Cost,
                    timestampMs, cancellationToken).ConfigureAwait(false);

            transaction.Commit();
            return id;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<JournalPeriodSummary> GetSummaryAsync(
        JournalPeriod period, string? key = null, CancellationToken cancellationToken = default)
    {
        var resolved = await ResolveKeyAsync(period, key, cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT basis, entries, profit, revenue, cost
                FROM journal_period_totals
                WHERE period = $period AND period_key = $key;
                """;
            command.Parameters.AddWithValue("$period", PeriodName(period));
            command.Parameters.AddWithValue("$key", resolved);

            var realized = 0d;
            var projected = 0d;
            var entries = 0;
            var revenue = 0d;
            var cost = 0d;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entries += reader.GetInt32(1);
                revenue += reader.GetDouble(3);
                cost += reader.GetDouble(4);
                if (reader.GetString(0) == nameof(ProfitBasis.Realized))
                    realized = reader.GetDouble(2);
                else
                    projected = reader.GetDouble(2);
            }

            return new JournalPeriodSummary(period, resolved, entries, realized, projected, revenue, cost);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<JournalEntry>> ListAsync(
        JournalPeriod period, string? key = null, CancellationToken cancellationToken = default)
    {
        var resolved = await ResolveKeyAsync(period, key, cancellationToken).ConfigureAwait(false);
        var (where, parameters) = WhereClause(period, resolved);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT id, ts_ms, session_id, module, item_id, basis, quantity, revenue, cost, profit, note
                FROM journal_entries
                WHERE {where}
                ORDER BY ts_ms DESC;
                """;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);

            var entries = new List<JournalEntry>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entries.Add(new JournalEntry(
                    reader.GetInt64(0),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    Enum.Parse<ProfitBasis>(reader.GetString(5)),
                    reader.GetDouble(6),
                    reader.GetDouble(7),
                    reader.GetDouble(8),
                    reader.GetDouble(9),
                    reader.GetString(10)));
            }
            return entries;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Running realized/projected tally for the period switcher, one point per UTC day.</summary>
    public async Task<IReadOnlyList<TallyPoint>> GetRunningTallyAsync(
        JournalPeriod period, string? key = null, CancellationToken cancellationToken = default)
    {
        var entries = await ListAsync(period, key, cancellationToken).ConfigureAwait(false);
        var running = new SortedDictionary<DateTime, (double Realized, double Projected)>();
        foreach (var entry in entries)
        {
            var day = entry.Timestamp.UtcDateTime.Date;
            running.TryGetValue(day, out var totals);
            running[day] = entry.Basis == ProfitBasis.Realized
                ? (totals.Realized + entry.Profit, totals.Projected)
                : (totals.Realized, totals.Projected + entry.Profit);
        }

        var realized = 0d;
        var projected = 0d;
        return running.Select(pair =>
        {
            realized += pair.Value.Realized;
            projected += pair.Value.Projected;
            return new TallyPoint(new DateTimeOffset(pair.Key, TimeSpan.Zero), realized, projected);
        }).ToArray();
    }

    public async Task<IReadOnlyList<string>> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT session_id FROM journal_entries
                GROUP BY session_id ORDER BY MAX(ts_ms) DESC;
                """;
            var sessions = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) sessions.Add(reader.GetString(0));
            return sessions;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _connection.BeginTransaction();
            await using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM journal_entries WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            if (deleted)
            {
                using var rebuild = _connection.CreateCommand();
                rebuild.Transaction = transaction;
                rebuild.CommandText = RebuildSql;
                rebuild.ExecuteNonQuery();
            }
            transaction.Commit();
            return deleted;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ExportCsvAsync(
        string path, JournalPeriod period, string? key = null, CancellationToken cancellationToken = default)
    {
        var entries = await ListAsync(period, key, cancellationToken).ConfigureAwait(false);
        await using var writer = new StreamWriter(path, false, Encoding.UTF8);
        await writer.WriteLineAsync("id,timestamp_utc,session,module,item,basis,quantity,revenue,cost,profit,note");
        foreach (var entry in entries)
        {
            await writer.WriteLineAsync(string.Join(",", new[]
            {
                entry.Id.ToString(CultureInfo.InvariantCulture),
                entry.Timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                Csv(entry.SessionId), Csv(entry.Module), Csv(entry.ItemId),
                entry.Basis.ToString(),
                entry.Quantity.ToString("R", CultureInfo.InvariantCulture),
                entry.Revenue.ToString("R", CultureInfo.InvariantCulture),
                entry.Cost.ToString("R", CultureInfo.InvariantCulture),
                entry.Profit.ToString("R", CultureInfo.InvariantCulture),
                Csv(entry.Note)
            }));
        }
    }

    /// <summary>Rebuilds every bucket from entries. Used on open and after a delete.</summary>
    public async Task RebuildBucketsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = RebuildSql;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void RebuildBuckets()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = RebuildSql;
        command.ExecuteNonQuery();
    }

    private async Task UpsertBucketAsync(
        SqliteTransaction transaction, string period, string key, string basis,
        double profit, double revenue, double cost, long timestampMs, CancellationToken cancellationToken)
    {
        await using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO journal_period_totals(period, period_key, basis, entries, profit, revenue, cost, updated_ts_ms)
            VALUES ($p, $k, $b, 1, $profit, $revenue, $cost, $ts)
            ON CONFLICT(period, period_key, basis) DO UPDATE SET
                entries = entries + 1,
                profit = profit + excluded.profit,
                revenue = revenue + excluded.revenue,
                cost = cost + excluded.cost,
                updated_ts_ms = excluded.updated_ts_ms;
            """;
        command.Parameters.AddWithValue("$p", period);
        command.Parameters.AddWithValue("$k", key);
        command.Parameters.AddWithValue("$b", basis);
        command.Parameters.AddWithValue("$profit", profit);
        command.Parameters.AddWithValue("$revenue", revenue);
        command.Parameters.AddWithValue("$cost", cost);
        command.Parameters.AddWithValue("$ts", timestampMs);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> ResolveKeyAsync(
        JournalPeriod period, string? key, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(key)) return key;
        if (period != JournalPeriod.Session)
            return JournalPeriods.KeyFor(period, DateTimeOffset.UtcNow, "");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "SELECT session_id FROM journal_entries ORDER BY ts_ms DESC LIMIT 1";
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value as string ?? "";
        }
        finally
        {
            _gate.Release();
        }
    }

    private static (string Where, List<(string Name, object Value)>) WhereClause(JournalPeriod period, string key)
    {
        var parameters = new List<(string, object)>();
        var where = period switch
        {
            JournalPeriod.Session => "session_id = $key",
            JournalPeriod.Month => "year = $year AND month = $month",
            JournalPeriod.Year => "year = $year",
            JournalPeriod.All => "1 = 1",
            _ => throw new ArgumentOutOfRangeException(nameof(period), period, "Unknown journal period.")
        };

        if (period == JournalPeriod.Session)
            parameters.Add(("$key", (object)key));
        else if (period == JournalPeriod.Month && DateTimeOffset.TryParseExact(
                     key + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
        {
            parameters.Add(("$year", (object)month.Year));
            parameters.Add(("$month", (object)month.Month));
        }
        else if (period == JournalPeriod.Month)
            throw new ArgumentException("A month key must look like yyyy-MM.", nameof(key));
        else if (period == JournalPeriod.Year && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var year))
            parameters.Add(("$year", (object)year));
        else if (period == JournalPeriod.Year)
            throw new ArgumentException("A year key must look like yyyy.", nameof(key));

        return (where, parameters);
    }

    private static IEnumerable<(string Period, string Key)> KeysFor(DateTimeOffset timestamp, string sessionId)
    {
        foreach (var period in new[] { JournalPeriod.Session, JournalPeriod.Month, JournalPeriod.Year, JournalPeriod.All })
            yield return (PeriodName(period), JournalPeriods.KeyFor(period, timestamp, sessionId));
    }

    private static string PeriodName(JournalPeriod period) => period switch
    {
        JournalPeriod.Session => "session",
        JournalPeriod.Month => "month",
        JournalPeriod.Year => "year",
        JournalPeriod.All => "all",
        _ => throw new ArgumentOutOfRangeException(nameof(period), period, "Unknown journal period.")
    };

    private static string Csv(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;

    private const string RebuildSql = """
        DELETE FROM journal_period_totals;

        INSERT INTO journal_period_totals(period, period_key, basis, entries, profit, revenue, cost, updated_ts_ms)
        SELECT 'session', session_id, basis, COUNT(*), SUM(profit), SUM(revenue), SUM(cost), MAX(ts_ms)
        FROM journal_entries GROUP BY session_id, basis;

        INSERT INTO journal_period_totals(period, period_key, basis, entries, profit, revenue, cost, updated_ts_ms)
        SELECT 'month', printf('%04d-%02d', year, month), basis, COUNT(*), SUM(profit), SUM(revenue), SUM(cost), MAX(ts_ms)
        FROM journal_entries GROUP BY year, month, basis;

        INSERT INTO journal_period_totals(period, period_key, basis, entries, profit, revenue, cost, updated_ts_ms)
        SELECT 'year', printf('%04d', year), basis, COUNT(*), SUM(profit), SUM(revenue), SUM(cost), MAX(ts_ms)
        FROM journal_entries GROUP BY year, basis;

        INSERT INTO journal_period_totals(period, period_key, basis, entries, profit, revenue, cost, updated_ts_ms)
        SELECT 'all', 'all', basis, COUNT(*), SUM(profit), SUM(revenue), SUM(cost), MAX(ts_ms)
        FROM journal_entries GROUP BY basis;
        """;

    public ValueTask DisposeAsync()
    {
        _connection.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
