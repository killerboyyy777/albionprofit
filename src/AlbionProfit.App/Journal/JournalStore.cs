using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.Sqlite;

using AlbionProfit.App.Common;

namespace AlbionProfit.App.Journal;

/// <summary>Progress of the one-off post-migration bucket rebuild.</summary>
public enum JournalBucketBuildState
{
    UpToDate,
    Pending,
    Running,
    Complete
}

/// <summary>
/// Durable journal. Entries carry their own UTC timestamp, character and session;
/// session/month/year/all-time totals live in indexed pre-aggregated buckets keyed by
/// character as well. A combined view sums across characters without mixing sessions.
/// </summary>
public sealed class JournalStore : IAsyncDisposable
{
    private readonly SqliteDatabase _db;
    private readonly string _databasePath;

    // Writes share a second, longer-lived gate. A post-migration rebuild holds it on a
    // worker while it aggregates through a separate WAL connection; reads need only the
    // per-connection gate, so the grid stays queryable during the rebuild.
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _bucketBuildSync = new();
    private Task? _bucketBuildTask;
    private CancellationTokenSource? _rebuildCts;
    private JournalBucketBuildState _bucketBuildState = JournalBucketBuildState.UpToDate;

    // The legacy character backfill runs once on a worker, never on the constructor's
    // calling (UI) thread. MigrateSchema flags only genuinely resolvable rows, so a
    // database whose empty-character rows have no matching session never schedules it
    // again and a later open does not repeat the old 6 s correlated scan.
    private readonly object _backfillSync = new();
    private Task? _backfillTask;
    private CancellationTokenSource? _backfillCts;
    private bool _backfillPending;

    /// <summary>Test seam: invoked on the backfill worker before it touches the database.</summary>
    internal static Action<string>? BackfillCommitHook;

    /// <summary>Test seam: counts constructor-side resolvability probes across opens.</summary>
    internal static int ResolvabilityProbeCount;

    /// <summary>
    /// Shutdown wait for the post-migration rebuild. A 100k-entry rebuild measures
    /// 2.6-6.1 s, so the old 5 s budget could expire while the worker was still
    /// writing on its own connection. Bounded, but long enough to cover a slow disk.
    /// </summary>
    internal TimeSpan RebuildDisposeTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Test seam: invoked on the rebuild worker just before it commits, with the
    /// database path so an unrelated store in a parallel test is never paused.
    /// </summary>
    internal static Action<string>? RebuildCommitHook;

    /// <summary>
    /// Test seam: invoked inside the StartSessionAsync transaction after the session
    /// INSERT but before the backfill marker reset. A test can throw here to verify the
    /// insert and marker reset roll back together. Receives the database path so an
    /// unrelated store is never affected.
    /// </summary>
    internal static Action<string>? SessionInsertHook;

    private readonly struct WriteLease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private async Task<WriteLease> EnterWriteAsync(CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new WriteLease(_writeGate);
    }

    public JournalStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("A database path is required.", nameof(databasePath));

        _databasePath = databasePath;
        _db = new SqliteDatabase(databasePath, SqlitePragmaMode.Wal);

        using var create = _db.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS journal_entries (
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_ms          INTEGER NOT NULL,
                ts_iso         TEXT NOT NULL,
                session_id     TEXT NOT NULL,
                character_name TEXT NOT NULL DEFAULT '',
                year           INTEGER NOT NULL,
                month          INTEGER NOT NULL,
                module         TEXT NOT NULL,
                item_id        TEXT NOT NULL DEFAULT '',
                basis          TEXT NOT NULL CHECK (basis IN ('Realized', 'Projected')),
                quantity       REAL NOT NULL DEFAULT 0,
                revenue        REAL NOT NULL DEFAULT 0,
                cost           REAL NOT NULL DEFAULT 0,
                profit         REAL NOT NULL,
                note           TEXT NOT NULL DEFAULT '',
                kind           TEXT NOT NULL DEFAULT 'manual',
                realized_silver REAL NOT NULL DEFAULT 0,
                projected_silver REAL NOT NULL DEFAULT 0,
                group_id       TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS ix_journal_ts ON journal_entries(ts_ms);
            CREATE INDEX IF NOT EXISTS ix_journal_session_ts ON journal_entries(session_id, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_journal_month_basis ON journal_entries(year, month, basis);
            CREATE INDEX IF NOT EXISTS ix_journal_basis_ts ON journal_entries(basis, ts_ms);
            -- A year filter followed by ORDER BY ts_ms used ix_journal_ts (or the
            -- month/basis index) plus a temp B-tree over ~98k rows: 0.29–0.40 s versus
            -- 0.016–0.033 s for All. These covering indexes make the filtered page a
            -- plain backwards index scan; results and ordering are unchanged.
            CREATE INDEX IF NOT EXISTS ix_journal_year_ts ON journal_entries(year, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_journal_month_ts ON journal_entries(year, month, ts_ms);

            CREATE TABLE IF NOT EXISTS journal_sessions (
                character_name TEXT NOT NULL,
                session_id     TEXT NOT NULL,
                started_utc    TEXT NOT NULL,
                closed_utc     TEXT,
                PRIMARY KEY (character_name, session_id)
            );
            """;
        create.ExecuteNonQuery();

        var migrated = MigrateSchema();
        // Buckets are maintained incrementally on every write. Rebuild only once,
        // after a schema migration or on the first open of an older database.
        using (var meta = _db.CreateCommand())
        {
            meta.CommandText = """
                CREATE TABLE IF NOT EXISTS journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT OR IGNORE INTO journal_meta(name, value) VALUES ('buckets_built', '0');
                """;
            meta.ExecuteNonQuery();
        }
        var needsRebuild = migrated;
        using (var marker = _db.CreateCommand())
        {
            marker.CommandText = "SELECT value FROM journal_meta WHERE name = 'buckets_built'";
            needsRebuild |= !string.Equals(marker.ExecuteScalar() as string, "1", StringComparison.Ordinal);
        }

        // The legacy character backfill used to run synchronously here on the calling
        // (UI) thread: 6.2 s at 100k rows because the correlated subquery had only a
        // composite (character_name, session_id) key to work with. MigrateSchema added
        // ix_journal_sessions_session_id and flagged only resolvable empty rows; the
        // UPDATE now runs once on a worker. Reads and the bucket rebuild await its task
        // before observing characters, so summary consistency is preserved. Rows with
        // no matching session are never flagged, so a later open skips them entirely.
        var isMemory = string.Equals(databasePath, ":memory:", StringComparison.Ordinal);
        if (_backfillPending && !isMemory)
            StartBackfill();

        // A backfill moves rows between characters, leaving the pre-aggregated buckets
        // stale even when buckets_built already reads '1'. Schedule the rebuild after
        // the backfill so the totals reflect the resolved owners.
        if (needsRebuild || _backfillPending)
        {
            using (var legacyGroups = _db.CreateCommand())
            {
                legacyGroups.CommandText =
                    "UPDATE journal_entries SET group_id = lower(hex(randomblob(16))) WHERE group_id = ''";
                legacyGroups.ExecuteNonQuery();
            }

            // Before: RebuildBuckets() here rebuilt every bucket synchronously in
            // the constructor — 2.6–6.1 s on the UI thread for a 100k-entry DB.
            // File-backed stores schedule the same rebuild once on a worker and
            // leave reads open via a separate WAL connection. In-memory stores
            // are always empty at open, so their rebuild is trivial and immediate.
            if (isMemory)
            {
                RebuildBuckets();
                using var done = _db.CreateCommand();
                done.CommandText = "UPDATE journal_meta SET value = '1' WHERE name = 'buckets_built'";
                done.ExecuteNonQuery();
                _bucketBuildState = JournalBucketBuildState.Complete;
            }
            else
            {
                _bucketBuildState = JournalBucketBuildState.Pending;
                _ = StartBucketRebuildAsync();
            }
        }
    }

    /// <summary>Progress of the one-off migration rebuild.</summary>
    public JournalBucketBuildState BucketBuildState
    {
        get { lock (_bucketBuildSync) return _bucketBuildState; }
    }

    public bool IsBucketBuildPending => BucketBuildState == JournalBucketBuildState.Pending;

    /// <summary>The single rebuild task, or null when no rebuild was needed.</summary>
    public Task? BucketBuildTask
    {
        get { lock (_bucketBuildSync) return _bucketBuildTask; }
    }

    /// <summary>The one-off legacy character backfill task, or null when none was needed.</summary>
    public Task? BackfillTask
    {
        get { lock (_backfillSync) return _backfillTask; }
    }

    /// <summary>
    /// Starts (or returns) the one-off post-migration rebuild. Idempotent: every caller,
    /// including the constructor and startup, gets the same task. The work runs on a
    /// worker and on a separate connection so this method never blocks the caller.
    /// </summary>
    public Task StartBucketRebuildAsync(CancellationToken cancellationToken = default)
    {
        lock (_bucketBuildSync)
        {
            if (_bucketBuildTask is not null) return _bucketBuildTask;
            if (_bucketBuildState != JournalBucketBuildState.Pending) return Task.CompletedTask;
            _bucketBuildState = JournalBucketBuildState.Running;
            // Keep a handle to the worker's token so shutdown can ask it to stop
            // instead of disposing the gate/connection out from under a live rebuild.
            _rebuildCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _bucketBuildTask = Task.Run(() => RebuildBucketsOnWorkerAsync(_rebuildCts.Token), CancellationToken.None);
            return _bucketBuildTask;
        }
    }

    /// <summary>
    /// Starts (or returns) the one-off legacy character backfill. Idempotent: the
    /// constructor and any explicit caller get the same worker task. The UPDATE runs
    /// on its own WAL connection under the shared write gate, so the caller's thread
    /// is never blocked by the correlated scan.
    /// </summary>
    private Task StartBackfill()
    {
        lock (_backfillSync)
        {
            if (_backfillTask is not null) return _backfillTask;
            _backfillCts = new CancellationTokenSource();
            var token = _backfillCts.Token;
            _backfillTask = Task.Run(() => BackfillOnWorkerAsync(token), CancellationToken.None);
            return _backfillTask;
        }
    }

    /// <summary>
    /// The legacy backfill SQL, preserved verbatim: ambiguous ids stay empty, a
    /// non-empty session character wins, and only rows with exactly one distinct
    /// session character are moved. Both correlated subqueries compare
    /// s.session_id directly (journal_sessions.session_id is NOT NULL after the
    /// migration's normalization) so ix_journal_sessions_session_id turns them
    /// into index seeks; wrapping the session column in COALESCE forced a full scan
    /// per row that SQLite could not seek.
    /// </summary>
    private const string BackfillSql = """
        UPDATE journal_entries SET character_name =
            COALESCE((SELECT s.character_name FROM journal_sessions s
                      WHERE s.session_id = journal_entries.session_id
                        AND s.character_name IS NOT NULL AND s.character_name <> ''
                      LIMIT 1), '')
        WHERE character_name = ''
          AND (SELECT COUNT(DISTINCT COALESCE(s.character_name, char(1))) FROM journal_sessions s
               WHERE s.session_id = journal_entries.session_id) = 1;
        """;

    private async Task BackfillOnWorkerAsync(CancellationToken cancellationToken)
    {
        BackfillCommitHook?.Invoke(_databasePath);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Pooling = false,
                DefaultTimeout = 5
            };
            await using var connection = new SqliteConnection(builder.ToString());
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout=5000;";
                pragma.ExecuteNonQuery();
            }

            using var transaction = connection.BeginTransaction();
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = BackfillSql;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            // The one-off resolution pass is complete. Record it atomically with the
            // UPDATE so a later open skips the probe and never rescans the rows the
            // backfill could not resolve.
            await using (var scanned = connection.CreateCommand())
            {
                scanned.Transaction = transaction;
                scanned.CommandText = "UPDATE journal_meta SET value = '1' WHERE name = 'backfill_scanned'";
                await scanned.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            transaction.Commit();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// True when at least one empty-character entry resolves to exactly one non-empty
    /// session character — the same predicate the backfill UPDATE moves. A row with no
    /// session, or a NULL-only/ambiguous id, never matches. Both subqueries compare
    /// s.session_id directly so ix_journal_sessions_session_id seeks instead of
    /// scanning every session per entry; this keeps the constructor-side probe cheap.
    /// The "nothing resolvable" marker in MigrateSchema stops later opens from probing
    /// at all once a pass has completed.
    /// </summary>
    private bool HasResolvableEmptyRows(SqliteTransaction transaction)
    {
        Interlocked.Increment(ref ResolvabilityProbeCount);
        using var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM journal_entries e
                WHERE e.character_name = ''
                  AND (SELECT COUNT(DISTINCT COALESCE(s.character_name, char(1)))
                       FROM journal_sessions s
                       WHERE s.session_id = e.session_id) = 1
                  AND EXISTS(
                       SELECT 1 FROM journal_sessions s
                       WHERE s.session_id = e.session_id
                         AND s.character_name IS NOT NULL AND s.character_name <> '')
            );
            """;
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    /// <summary>
    /// Cheap, index-backed check for any empty-character row. Only a pass that actually
    /// examined rows is worth recording: a fresh database with no empties must leave the
    /// marker unset so a later open can still resolve rows added in the meantime.
    /// </summary>
    private bool HasEmptyCharacterRows(SqliteTransaction transaction)
    {
        using var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM journal_entries WHERE character_name = '')";
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    private async Task RebuildBucketsOnWorkerAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Buckets are keyed by character. The backfill may still be running on
            // its own worker, so wait for it before aggregating or the totals would
            // reflect the pre-backfill owners.
            var backfill = BackfillTask;
            if (backfill is not null) await backfill.ConfigureAwait(false);

            // Hold only the write gate: normal reads keep using _db.Gate on the main
            // connection and see either the old or the committed totals, never a
            // half-rebuilt table. No write can interleave with the aggregate.
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var builder = new SqliteConnectionStringBuilder
                {
                    DataSource = _databasePath,
                    Pooling = false,
                    DefaultTimeout = 5
                };
                await using var connection = new SqliteConnection(builder.ToString());
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                using (var pragma = connection.CreateCommand())
                {
                    pragma.CommandText = "PRAGMA busy_timeout=5000;";
                    pragma.ExecuteNonQuery();
                }

                using var transaction = connection.BeginTransaction();
                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = RebuildSql;
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                RebuildCommitHook?.Invoke(_databasePath);
                transaction.Commit();

                // Mark complete only after the totals are committed: a reopen never
                // repeats the rebuild, and no stale total is visible afterwards.
                await using var marker = connection.CreateCommand();
                marker.CommandText = "UPDATE journal_meta SET value = '1' WHERE name = 'buckets_built'";
                await marker.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
            lock (_bucketBuildSync) _bucketBuildState = JournalBucketBuildState.Complete;
        }
        catch
        {
            // A failed/cancelled build stays pending so a later open can retry it.
            lock (_bucketBuildSync)
            {
                _bucketBuildState = JournalBucketBuildState.Pending;
                _bucketBuildTask = null;
            }
            throw;
        }
    }

    public async Task<long> AddAsync(
        NewJournalEntry entry,
        string characterName = "",
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.SessionId)) throw new ArgumentException("A session id is required.", nameof(entry));

        var utc = entry.Timestamp.ToUniversalTime();
        var timestampMs = utc.ToUnixTimeMilliseconds();
        var iso = utc.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
        var basis = entry.Basis.ToString();
        var actualSession = sessionId ?? entry.SessionId;

        using var writeLease = await EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();

            await using var insert = _db.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO journal_entries
                    (ts_ms, ts_iso, session_id, character_name, year, month, module, item_id,
                     basis, quantity, revenue, cost, profit, note, group_id, kind,
                     realized_silver, projected_silver)
                VALUES
                    ($ts, $iso, $session, $character, $year, $month, $module, $item,
                     $basis, $qty, $revenue, $cost, $profit, $note, $group, $module,
                     $realized, $projected);
                """;
            insert.Parameters.AddWithValue("$ts", timestampMs);
            insert.Parameters.AddWithValue("$iso", iso);
            insert.Parameters.AddWithValue("$session", actualSession);
            insert.Parameters.AddWithValue("$character", characterName ?? "");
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
            insert.Parameters.AddWithValue("$group", Guid.NewGuid().ToString("N"));
            insert.Parameters.AddWithValue("$realized", basis == nameof(ProfitBasis.Realized) ? entry.Profit : 0);
            insert.Parameters.AddWithValue("$projected", basis == nameof(ProfitBasis.Projected) ? entry.Profit : 0);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var idCommand = _db.CreateCommand();
            idCommand.Transaction = transaction;
            idCommand.CommandText = "SELECT last_insert_rowid()";
            var id = (long)(await idCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;

            // Same rule as the startup RebuildSql: realized feed revenue, projected
            // feed cost. Otherwise totals change silently on the next restart.
            var realized = string.Equals(basis, nameof(ProfitBasis.Realized), StringComparison.Ordinal);
            foreach (var (period, key) in KeysFor(utc, actualSession))
                // RebuildSql counts a leg only when its silver amount is non-zero.
                await UpsertBucketAsync(transaction, period, key, characterName ?? "", basis,
                    entry.Profit, realized ? entry.Profit : 0, realized ? 0 : entry.Profit,
                    timestampMs, cancellationToken, entryDelta: entry.Profit != 0 ? 1 : 0)
                    .ConfigureAwait(false);

            transaction.Commit();
            return id;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<JournalPeriodSummary> GetSummaryAsync(
        JournalPeriod period,
        string? key = null,
        string? characterName = null,
        CancellationToken cancellationToken = default)
    {
        // Totals are exactly what the one-off post-migration rebuild computes. A
        // caller opening an older DB must never observe the pre-rebuild buckets;
        // grid/detail reads stay open on the main connection while it runs. The
        // rebuild itself waits for the backfill, but wait here too so a summary
        // never reflects pre-backfill owners even if no rebuild was scheduled.
        var backfill = BackfillTask;
        if (backfill is not null) await backfill.ConfigureAwait(false);
        var rebuild = BucketBuildTask;
        if (rebuild is not null) await rebuild.ConfigureAwait(false);

        var resolved = await ResolveKeyAsync(period, key, cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = $"""
                SELECT basis, entries, profit, revenue, cost
                FROM journal_period_totals
                WHERE period = $period AND period_key = $key
                {(characterName is null ? "" : "AND character_name = $character")};
                """;
            command.Parameters.AddWithValue("$period", PeriodName(period));
            command.Parameters.AddWithValue("$key", resolved);
            if (characterName is not null) command.Parameters.AddWithValue("$character", characterName);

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
                    realized += reader.GetDouble(2);
                else
                    projected += reader.GetDouble(2);
            }

            return new JournalPeriodSummary(period, resolved, entries, realized, projected, revenue, cost);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<JournalEntry>> ListAsync(
        JournalPeriod period,
        string? key = null,
        string? characterName = null,
        CancellationToken cancellationToken = default)
    {
        var backfill = BackfillTask;
        if (backfill is not null) await backfill.ConfigureAwait(false);

        var resolved = await ResolveKeyAsync(period, key, cancellationToken).ConfigureAwait(false);
        var (where, parameters) = WhereClause(period, resolved, characterName);

        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = $"""
                SELECT id, ts_ms, session_id, character_name, module, item_id, basis,
                       quantity, revenue, cost, profit, note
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
                    reader.GetString(5),
                    Enum.Parse<ProfitBasis>(reader.GetString(6)),
                    Number(reader, 7),
                    Number(reader, 8),
                    Number(reader, 9),
                    Number(reader, 10),
                    reader.GetString(11)));
            }
            return entries;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<TallyPoint>> GetRunningTallyAsync(
        JournalPeriod period, string? key = null, string? characterName = null,
        CancellationToken cancellationToken = default)
    {
        var backfill = BackfillTask;
        if (backfill is not null) await backfill.ConfigureAwait(false);

        var resolved = await ResolveKeyAsync(period, key, cancellationToken).ConfigureAwait(false);
        var (where, parameters) = WhereClause(period, resolved, characterName);

        // Both silver figures live on every detailed row: AddDetailedAsync writes
        // basis='Realized' and profit=realized even when only projected_silver is set.
        // Reading basis/profit here would silently drop projected-only rows, so sum the
        // two columns directly under the same filter ListAsync applies.
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = $"""
                SELECT ts_ms, realized_silver, projected_silver
                FROM journal_entries
                WHERE {where}
                ORDER BY ts_ms, id;
                """;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);

            var running = new SortedDictionary<DateTime, (double Realized, double Projected)>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var day = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)).UtcDateTime.Date;
                running.TryGetValue(day, out var totals);
                running[day] = (totals.Realized + Number(reader, 1), totals.Projected + Number(reader, 2));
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
        finally
        {
            _db.Gate.Release();
        }
    }

    /// <summary>
    /// Starts (or restores) a session. A newly inserted session row can make previously
    /// unresolvable empty-character entries resolvable, so every insert clears the permanent
    /// "nothing left to backfill" marker. The next open re-runs the cheap, index-backed probe
    /// and, if anything now resolves, offloads the backfill to a worker again. The marker row
    /// is ensured with INSERT OR IGNORE in case a legacy database does not carry it yet; no
    /// other meta marker is touched by this reset.
    /// </summary>
    public async Task StartSessionAsync(string characterName, string sessionId, DateTimeOffset startedUtc,
        CancellationToken cancellationToken = default)
    {
        // The session INSERT and the backfill-marker reset must be all-or-nothing: a crash
        // between two autocommit statements would leave the session durable but the marker
        // stuck at '1', so late-resolvable rows would never be healed. Both run inside ONE
        // transaction; disposing an uncommitted transaction rolls back every statement.
        using var writeLease = await EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            await using var command = _db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO journal_sessions(character_name, session_id, started_utc)
                VALUES ($character, $session, $started);
                """;
            command.Parameters.AddWithValue("$character", characterName);
            command.Parameters.AddWithValue("$session", sessionId);
            command.Parameters.AddWithValue("$started", Format(startedUtc));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            // Test seam: a throw here simulates a crash after the insert and before the
            // marker reset; the transaction must roll the insert back with it.
            SessionInsertHook?.Invoke(_databasePath);

            command.CommandText = """
                INSERT OR IGNORE INTO journal_meta(name, value) VALUES ('backfill_scanned', '0');
                UPDATE journal_meta SET value = '0' WHERE name = 'backfill_scanned';
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            transaction.Commit();
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public Task CloseSessionAsync(string characterName, string sessionId, DateTimeOffset closedUtc,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync("""
            UPDATE journal_sessions SET closed_utc = $closed
            WHERE character_name = $character AND session_id = $session AND closed_utc IS NULL;
            """, command =>
            {
                command.Parameters.AddWithValue("$character", characterName);
                command.Parameters.AddWithValue("$session", sessionId);
                command.Parameters.AddWithValue("$closed", Format(closedUtc));
            }, cancellationToken);

    /// <summary>Deletes only closed sessions older than the cutoff; open sessions are never touched.</summary>
    /// <summary>One SQL aggregate for the whole filtered set; never materializes the rows.</summary>
    public async Task<JournalSummary> GetFullSummaryAsync(
        JournalPeriod period, string? key, string? characterName, string? kind = null,
        string? session = null, CancellationToken cancellationToken = default)
    {
        // KPIs read journal_entries directly, so they must observe the post-backfill
        // owners just like ListAsync/StreamDetailedAsync/GetSummaryAsync do. Without
        // this await the strip can show pre-backfill characters (or empty owners).
        var backfill = BackfillTask;
        if (backfill is not null) await backfill.ConfigureAwait(false);

        // For Session the caller supplies the resolved key; a blank key must not be
        // replaced with the latest session the way QueryDetailedAsync does for the grid.
        var resolved = period == JournalPeriod.Session ? key ?? "" :
            await ResolveKeyAsync(period, key, cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (where, parameters) = WhereClause(period, resolved, characterName, kind, session);
            await using var command = _db.CreateCommand();
            command.CommandText = $"""
                SELECT COUNT(*), COALESCE(SUM(realized_silver), 0), COALESCE(SUM(projected_silver), 0),
                       COALESCE((SELECT item_id FROM journal_entries WHERE {where}
                                 ORDER BY (realized_silver + projected_silver) DESC LIMIT 1), ''),
                       COALESCE((SELECT MAX(realized_silver + projected_silver) FROM journal_entries WHERE {where}), 0);
                """;
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value);
            // A CTE binds each filter parameter once while still providing the best item.
            command.CommandText = $"""
                WITH filtered AS (
                    SELECT realized_silver, projected_silver, item_id, ts_ms, id FROM journal_entries WHERE {where}
                )
                SELECT COUNT(*), COALESCE(SUM(realized_silver), 0), COALESCE(SUM(projected_silver), 0),
                       COALESCE((SELECT item_id FROM filtered
                                 ORDER BY (realized_silver + projected_silver) DESC, ts_ms DESC, id DESC
                                 LIMIT 1), ''),
                       COALESCE((SELECT MAX(realized_silver + projected_silver) FROM filtered), 0)
                FROM filtered;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return new JournalSummary(0, 0, 0, "", 0);
            return new JournalSummary(reader.GetDouble(1), reader.GetDouble(2), reader.GetInt32(0),
                Text(reader, 3), reader.GetDouble(4));
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public Task PruneClosedSessionsAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) =>
        ExecuteAsync("""
            DELETE FROM journal_sessions WHERE closed_utc IS NOT NULL AND closed_utc < $cutoff;
            """, command =>
            {
                command.Parameters.AddWithValue("$cutoff", Format(cutoff));
            }, cancellationToken);

    private readonly record struct RemovedEntry(
        string SessionId, int Year, int Month, string Character, double Realized, double Projected, long TsMs);

    /// <summary>Removes expired closed sessions together with their entries and session buckets.</summary>
    public async Task PruneSessionsWithEntriesAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        using var writeLease = await EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // session_id is only unique per character; deleting by id alone can wipe
            // another character's open session with the same id.
            var sessions = new List<(string Character, string Session)>();
            await using (var select = _db.CreateCommand())
            {
                select.CommandText =
                    "SELECT character_name, session_id FROM journal_sessions WHERE closed_utc IS NOT NULL AND closed_utc < $cutoff";
                select.Parameters.AddWithValue("$cutoff", Format(cutoff));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    // A legacy row can have a NULL owner: never delete an unknown owner's
                    // session or entries. Skip it and leave retention for the rest.
                    if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
                    sessions.Add((reader.GetString(0), reader.GetString(1)));
                }
            }

            // Ambiguity must be judged before any session row is removed, otherwise a
            // later iteration sees only one owner and would delete an unattributed row.
            var ambiguousSessions = new HashSet<string>(StringComparer.Ordinal);
            await using (var ambiguous = _db.CreateCommand())
            {
                ambiguous.CommandText =
                    // A NULL owner is its own owner: COUNT(DISTINCT) would ignore it and
                    // wrongly leave an unattributed entry deletable by the named session.
                    "SELECT COALESCE(session_id, '') FROM journal_sessions GROUP BY COALESCE(session_id, '') HAVING COUNT(DISTINCT COALESCE(character_name, char(1))) > 1";
                await using var reader = await ambiguous.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (reader.IsDBNull(0)) continue;
                    ambiguousSessions.Add(reader.GetString(0));
                }
            }

            if (sessions.Count == 0) return; // nothing pruned: never rebuild buckets

            using var transaction = _db.Connection.BeginTransaction();
            // Capture the exact rows the deletes remove so their month/year/all
            // contributions can be subtracted instead of rebuilding every bucket.
            var removed = new List<RemovedEntry>();
            foreach (var (character, session) in sessions)
            {
                var orphanClause = ambiguousSessions.Contains(session)
                    ? ""
                    : " OR (character_name = '' AND (SELECT COUNT(DISTINCT COALESCE(s.character_name, char(1))) "
                      + "FROM journal_sessions s WHERE s.session_id = journal_entries.session_id) = 1)";
                await using (var select = _db.CreateCommand())
                {
                    select.Transaction = transaction;
                    select.CommandText =
                        "SELECT year, month, character_name, realized_silver, projected_silver, ts_ms "
                        + "FROM journal_entries WHERE session_id = $session "
                        + "AND (character_name = $character" + orphanClause + ");";
                    select.Parameters.AddWithValue("$session", session);
                    select.Parameters.AddWithValue("$character", character);
                    await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        removed.Add(new RemovedEntry(
                            session, reader.GetInt32(0), reader.GetInt32(1), Text(reader, 2),
                            reader.IsDBNull(3) ? 0 : reader.GetDouble(3),
                            reader.IsDBNull(4) ? 0 : reader.GetDouble(4),
                            reader.GetInt64(5)));
                }

                await using var deleteEntries = _db.CreateCommand();
                deleteEntries.Transaction = transaction;
                deleteEntries.CommandText =
                    "DELETE FROM journal_entries WHERE session_id = $session AND character_name = $character";
                deleteEntries.Parameters.AddWithValue("$session", session);
                deleteEntries.Parameters.AddWithValue("$character", character);
                await deleteEntries.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                // Rows that predate character_name (or were never backfilled) have
                // an empty character; they belong to this session and must not become orphans.
                if (!ambiguousSessions.Contains(session))
                {
                    await using var deleteOrphans = _db.CreateCommand();
                    deleteOrphans.Transaction = transaction;
                    deleteOrphans.CommandText = """
                        DELETE FROM journal_entries WHERE session_id = $session AND character_name = ''
                          AND (SELECT COUNT(DISTINCT COALESCE(s.character_name, char(1))) FROM journal_sessions s
                               WHERE s.session_id = journal_entries.session_id) = 1;
                        """;
                    deleteOrphans.Parameters.AddWithValue("$session", session);
                    await deleteOrphans.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                // The session bucket is not deleted here: DeltaPeriodBucketsAsync below
                // subtracts each removed row from its (session, character) bucket. A plain
                // DELETE keyed only by the owning character missed legacy/orphan rows
                // stored under an empty character, leaving their totals stale until a rebuild.

                await using var deleteSession = _db.CreateCommand();
                deleteSession.Transaction = transaction;
                deleteSession.CommandText =
                    "DELETE FROM journal_sessions WHERE session_id = $session AND character_name = $character AND closed_utc IS NOT NULL";
                deleteSession.Parameters.AddWithValue("$session", session);
                deleteSession.Parameters.AddWithValue("$character", character);
                await deleteSession.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Before: RebuildBuckets(transaction) rebuilt every bucket on each daily
            // prune — 12.4–14.6 s holding the journal gate with 100k entries. After:
            // one upsert per basis per (month/year/all) of the deleted rows only, in
            // the same transaction, so a crash still cannot leave stale totals.
            await DeltaPeriodBucketsAsync(transaction, removed, cancellationToken).ConfigureAwait(false);
            transaction.Commit();
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private static IEnumerable<(string Period, string Key)> PeriodKeys(string monthKey, string yearKey)
    {
        yield return ("month", monthKey);
        yield return ("year", yearKey);
        yield return ("all", "all");
    }

    /// <summary>
    /// Subtracts the deleted rows' contribution from every bucket they fed, including the
    /// (session, character) bucket. The session bucket used to be deleted by owning character
    /// only, so orphan rows stored under an empty character kept their totals until a rebuild.
    /// </summary>
    private async Task DeltaPeriodBucketsAsync(SqliteTransaction transaction,
        IReadOnlyList<RemovedEntry> entries, CancellationToken cancellationToken)
    {
        foreach (var entry in entries)
        {
            var monthKey = entry.Year.ToString("0000", CultureInfo.InvariantCulture) + "-"
                           + entry.Month.ToString("00", CultureInfo.InvariantCulture);
            var yearKey = entry.Year.ToString(CultureInfo.InvariantCulture);
            // PeriodKeys covers month/year/all; the session key is per removed row so a
            // pruned session's own totals fall to zero in the same transaction.
            var allKeys = PeriodKeys(monthKey, yearKey).Append(("session", entry.SessionId));
            if (entry.Realized != 0)
                foreach (var (period, key) in allKeys)
                    await UpsertBucketAsync(transaction, period, key, entry.Character,
                        nameof(ProfitBasis.Realized), -entry.Realized, -entry.Realized, 0, entry.TsMs,
                        cancellationToken, -1).ConfigureAwait(false);
            if (entry.Projected != 0)
                foreach (var (period, key) in allKeys)
                    await UpsertBucketAsync(transaction, period, key, entry.Character,
                        nameof(ProfitBasis.Projected), -entry.Projected, 0, -entry.Projected, entry.TsMs,
                        cancellationToken, -1).ConfigureAwait(false);
        }
    }

    /// <summary>Closes open sessions left by a crash or forced kill before a restart.</summary>
    public Task CloseStaleOpenSessionsAsync(string characterName, DateTimeOffset startedBeforeUtc,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync("""
            UPDATE journal_sessions SET closed_utc = $closed
            WHERE character_name = $character AND closed_utc IS NULL AND started_utc < $before;
            """, command =>
            {
                command.Parameters.AddWithValue("$character", characterName);
                command.Parameters.AddWithValue("$closed", Format(startedBeforeUtc));
                command.Parameters.AddWithValue("$before", Format(startedBeforeUtc));
            }, cancellationToken);

    /// <summary>
    /// Closes stale open sessions for every character. A crash can leave more than the
    /// active character's session open; the single-instance guard keeps a second process
    /// from using this to close the first process's live session.
    /// </summary>
    public Task CloseStaleOpenSessionsAsync(DateTimeOffset startedBeforeUtc,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync("""
            UPDATE journal_sessions SET closed_utc = $closed
            WHERE closed_utc IS NULL AND started_utc < $before;
            """, command =>
            {
                command.Parameters.AddWithValue("$closed", Format(startedBeforeUtc));
                command.Parameters.AddWithValue("$before", Format(startedBeforeUtc));
            }, cancellationToken);

    public async Task<string?> GetOpenSessionAsync(string characterName, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                SELECT session_id FROM journal_sessions
                WHERE character_name = $character AND closed_utc IS NULL
                ORDER BY started_utc DESC LIMIT 1;
                """;
            command.Parameters.AddWithValue("$character", characterName);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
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
            _db.Gate.Release();
        }
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        using var writeLease = await EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            await using var command = _db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM journal_entries WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            if (deleted)
            {
                using var rebuild = _db.CreateCommand();
                rebuild.Transaction = transaction;
                rebuild.CommandText = RebuildSql;
                rebuild.ExecuteNonQuery();
            }
            transaction.Commit();
            return deleted;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task ExportCsvAsync(
        string path, JournalPeriod period, string? key = null, string? characterName = null,
        CancellationToken cancellationToken = default)
    {
        var entries = await ListAsync(period, key, characterName, cancellationToken).ConfigureAwait(false);
        await using var writer = new StreamWriter(path, false, Encoding.UTF8);
        await writer.WriteLineAsync("id,timestamp_utc,character,session,module,item,basis,quantity,revenue,cost,profit,note");
        foreach (var entry in entries)
        {
            await writer.WriteLineAsync(string.Join(",", new[]
            {
                entry.Id.ToString(CultureInfo.InvariantCulture),
                entry.Timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                CsvOut.Quote(entry.CharacterName), CsvOut.Quote(entry.SessionId), CsvOut.Quote(entry.Module), CsvOut.Quote(entry.ItemId),
                entry.Basis.ToString(),
                entry.Quantity.ToString("R", CultureInfo.InvariantCulture),
                entry.Revenue.ToString("R", CultureInfo.InvariantCulture),
                entry.Cost.ToString("R", CultureInfo.InvariantCulture),
                entry.Profit.ToString("R", CultureInfo.InvariantCulture),
                CsvOut.Quote(entry.Note)
            }));
        }
    }

    public async Task RebuildBucketsAsync(CancellationToken cancellationToken = default)
    {
        using var writeLease = await EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            await using var command = _db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = RebuildSql;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            transaction.Commit();
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private void RebuildBuckets()
    {
        using var transaction = _db.Connection.BeginTransaction();
        RebuildBuckets(transaction);
        transaction.Commit();
    }

    /// <summary>Rebuilds using an existing transaction so deletes and buckets commit atomically.</summary>
    private void RebuildBuckets(SqliteTransaction transaction)
    {
        using var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = RebuildSql;
        command.ExecuteNonQuery();
    }

    private async Task ExecuteAsync(string sql, Action<SqliteCommand> configure, CancellationToken cancellationToken)
    {
        using var writeLease = await EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = sql;
            configure(command);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private async Task UpsertBucketAsync(
        SqliteTransaction transaction, string period, string key, string character, string basis,
        double profit, double revenue, double cost, long timestampMs, CancellationToken cancellationToken,
        int entryDelta = 1)
    {
        await using var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO journal_period_totals
                (period, period_key, basis, character_name, entries, profit, revenue, cost, updated_ts_ms)
            VALUES ($p, $k, $b, $c, $delta, $profit, $revenue, $cost, $ts)
            ON CONFLICT(period, period_key, basis, character_name) DO UPDATE SET
                entries = entries + $delta,
                profit = profit + excluded.profit,
                revenue = revenue + excluded.revenue,
                cost = cost + excluded.cost,
                updated_ts_ms = excluded.updated_ts_ms;
            """;
        command.Parameters.AddWithValue("$p", period);
        command.Parameters.AddWithValue("$k", key);
        command.Parameters.AddWithValue("$b", basis);
        command.Parameters.AddWithValue("$c", character);
        command.Parameters.AddWithValue("$delta", entryDelta);
        command.Parameters.AddWithValue("$profit", profit);
        command.Parameters.AddWithValue("$revenue", revenue);
        command.Parameters.AddWithValue("$cost", cost);
        command.Parameters.AddWithValue("$ts", timestampMs);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> AddDetailedAsync(JournalEntryInput entry, CancellationToken cancellationToken = default)
    {
        // A queued capture handler must never write an entry after its session was
        // closed at shutdown; an empty session id is not a valid journal fact.
        if (string.IsNullOrWhiteSpace(entry.SessionId))
            throw new ArgumentException("A journal entry requires a session id.", nameof(entry));
        using var writeLease = await EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            var id = await InsertDetailedAsync(transaction, entry, cancellationToken).ConfigureAwait(false);
            var utc = entry.Timestamp.ToUniversalTime();
            foreach (var (period, key) in KeysFor(utc, entry.SessionId))
            {
                if (entry.RealizedSilver != 0)
                    await UpsertBucketAsync(transaction, period, key, entry.CharacterId,
                        nameof(ProfitBasis.Realized), entry.RealizedSilver, entry.RealizedSilver, 0,
                        utc.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);
                if (entry.ProjectedSilver != 0)
                    await UpsertBucketAsync(transaction, period, key, entry.CharacterId,
                        nameof(ProfitBasis.Projected), entry.ProjectedSilver, 0, entry.ProjectedSilver,
                        utc.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);
            }
            transaction.Commit();
            return id;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    /// <summary>
    /// Writes a whole batch in ONE transaction (one gate/write-lease acquisition instead of
    /// one per leg). CSV imports use this so 100k rows do not pay 100k transaction commits.
    /// All-or-nothing: a cancellation or failure rolls back every leg in the batch.
    /// </summary>
    public async Task<int> AddDetailedBatchAsync(IReadOnlyList<JournalEntryInput> entries,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0) return 0;
        foreach (var entry in entries)
            if (string.IsNullOrWhiteSpace(entry.SessionId))
                throw new ArgumentException("A journal entry requires a session id.", nameof(entries));

        using var writeLease = await EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await InsertDetailedAsync(transaction, entry, cancellationToken).ConfigureAwait(false);
                var utc = entry.Timestamp.ToUniversalTime();
                foreach (var (period, key) in KeysFor(utc, entry.SessionId))
                {
                    if (entry.RealizedSilver != 0)
                        await UpsertBucketAsync(transaction, period, key, entry.CharacterId,
                            nameof(ProfitBasis.Realized), entry.RealizedSilver, entry.RealizedSilver, 0,
                            utc.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);
                    if (entry.ProjectedSilver != 0)
                        await UpsertBucketAsync(transaction, period, key, entry.CharacterId,
                            nameof(ProfitBasis.Projected), entry.ProjectedSilver, 0, entry.ProjectedSilver,
                            utc.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);
                }
            }
            transaction.Commit();
            return entries.Count;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private async Task<long> InsertDetailedAsync(SqliteTransaction transaction, JournalEntryInput entry,
        CancellationToken cancellationToken)
    {
        var utc = entry.Timestamp.ToUniversalTime();
        await using var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO journal_entries
                (ts_ms, ts_iso, session_id, character_name, year, month, module, item_id,
                 basis, quantity, revenue, cost, profit, note, kind,
                 realized_silver, projected_silver, group_id)
            VALUES
                ($ts, $iso, $session, $character, $year, $month, $kind, $item,
                 'Realized', $qty, $realized, $projected, $realized, $note, $kind,
                 $realized, $projected, $group);
            """;
        command.Parameters.AddWithValue("$ts", utc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$iso", utc.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$session", entry.SessionId);
        command.Parameters.AddWithValue("$character", entry.CharacterId);
        command.Parameters.AddWithValue("$year", utc.Year);
        command.Parameters.AddWithValue("$month", utc.Month);
        command.Parameters.AddWithValue("$kind", entry.Kind);
        command.Parameters.AddWithValue("$item", entry.ItemId);
        command.Parameters.AddWithValue("$qty", entry.Quantity);
        command.Parameters.AddWithValue("$realized", entry.RealizedSilver);
        command.Parameters.AddWithValue("$projected", entry.ProjectedSilver);
        command.Parameters.AddWithValue("$note", entry.Notes ?? "");
        command.Parameters.AddWithValue("$group", entry.GroupId ?? Guid.NewGuid().ToString("N"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await using var idCommand = _db.CreateCommand();
        idCommand.Transaction = transaction;
        idCommand.CommandText = "SELECT last_insert_rowid()";
        return (long)(await idCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>
    /// Same filter/order as <see cref="QueryDetailedAsync"/> but yields rows one at a
    /// time so a 100k-row CSV export never materializes a list on the caller's thread.
    /// </summary>
    public async IAsyncEnumerable<JournalDetail> StreamDetailedAsync(
        string? character = null,
        string? session = null,
        int? year = null,
        int? month = null,
        string? kind = null,
        string? group = null,
        int limit = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var backfill = BackfillTask;
        if (backfill is not null) await backfill.ConfigureAwait(false);

        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            var conditions = new List<string>();
            void Add(string sql, string name, object value)
            {
                conditions.Add(sql);
                command.Parameters.AddWithValue(name, value);
            }
            if (character is not null) Add("character_name = $character", "$character", character);
            if (session is not null) Add("session_id = $session", "$session", session);
            if (year.HasValue) Add("year = $year", "$year", year.Value);
            if (month.HasValue) Add("month = $month", "$month", month.Value);
            if (kind is not null) Add("kind = $kind", "$kind", kind);
            if (group is not null) Add("group_id = $group", "$group", group);
            command.CommandText = "SELECT id, group_id, ts_ms, session_id, character_name, module, item_id, "
                + "quantity, realized_silver, projected_silver, note FROM journal_entries"
                + (conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "")
                + " ORDER BY ts_ms DESC"
                + (limit > 0 ? " LIMIT $limit" : "");
            if (limit > 0) command.Parameters.AddWithValue("$limit", limit);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                yield return new JournalDetail(
                    reader.GetInt64(0), Text(reader, 1),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                    Text(reader, 4), Text(reader, 3), Text(reader, 5), Text(reader, 6),
                    Number(reader, 7), Number(reader, 8), Number(reader, 9), Text(reader, 10));
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<JournalDetail>> QueryDetailedAsync(
        string? character = null,
        string? session = null,
        int? year = null,
        int? month = null,
        string? kind = null,
        string? group = null,
        int limit = 0,
        CancellationToken cancellationToken = default)
    {
        var result = new List<JournalDetail>();
        await foreach (var entry in StreamDetailedAsync(character, session, year, month, kind, group, limit,
                           cancellationToken).ConfigureAwait(false))
            result.Add(entry);
        return result;
    }

    /// <summary>
    /// Oldest journal entry timestamp in one MIN aggregate; no rows are materialised.
    /// Null means the journal is empty. Open sessions have no timestamp column of their
    /// own, so the entry timestamp is the same signal the legacy check always used.
    /// </summary>
    public async Task<DateTimeOffset?> OldestTimestampAsync(CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "SELECT MIN(ts_ms) FROM journal_entries;";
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

    private async Task<JournalEntryInput?> ReadEntryAsync(long id, SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ts_ms, session_id, character_name, kind, item_id, quantity,
                   realized_silver, projected_silver, note, group_id
            FROM journal_entries WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return new JournalEntryInput(
            Text(reader, 3), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
            Text(reader, 2), Text(reader, 1), Text(reader, 4), Number(reader, 5),
            Number(reader, 6), Number(reader, 7), Text(reader, 8), Text(reader, 9));
    }

    private async Task ApplyDeltaAsync(SqliteTransaction transaction, JournalEntryInput entry, int sign,
        CancellationToken cancellationToken)
    {
        var utc = entry.Timestamp.ToUniversalTime();
        foreach (var (period, key) in KeysFor(utc, entry.SessionId))
        {
            if (entry.RealizedSilver != 0)
                await UpsertBucketAsync(transaction, period, key, entry.CharacterId, nameof(ProfitBasis.Realized),
                    sign * entry.RealizedSilver, sign * entry.RealizedSilver, 0,
                    utc.ToUnixTimeMilliseconds(), cancellationToken, sign).ConfigureAwait(false);
            if (entry.ProjectedSilver != 0)
                await UpsertBucketAsync(transaction, period, key, entry.CharacterId, nameof(ProfitBasis.Projected),
                    sign * entry.ProjectedSilver, 0, sign * entry.ProjectedSilver,
                    utc.ToUnixTimeMilliseconds(), cancellationToken, sign).ConfigureAwait(false);
        }
    }

    public async Task<bool> UpdateDetailedAsync(long id, JournalEntryInput entry,
        CancellationToken cancellationToken = default)
    {
        using var writeLease = await EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            var utc = entry.Timestamp.ToUniversalTime();
            await using var command = _db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE journal_entries SET
                    ts_ms = $ts, ts_iso = $iso, session_id = $session, character_name = $character,
                    year = $year, month = $month, module = $kind, item_id = $item,
                    quantity = $qty, realized_silver = $realized, projected_silver = $projected,
                    profit = $realized, note = $note, kind = $kind, group_id = $group
                WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$ts", utc.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$iso", utc.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$session", entry.SessionId);
            command.Parameters.AddWithValue("$character", entry.CharacterId);
            command.Parameters.AddWithValue("$year", utc.Year);
            command.Parameters.AddWithValue("$month", utc.Month);
            command.Parameters.AddWithValue("$kind", entry.Kind);
            command.Parameters.AddWithValue("$item", entry.ItemId);
            command.Parameters.AddWithValue("$qty", entry.Quantity);
            command.Parameters.AddWithValue("$realized", entry.RealizedSilver);
            command.Parameters.AddWithValue("$projected", entry.ProjectedSilver);
            command.Parameters.AddWithValue("$note", entry.Notes ?? "");
            command.Parameters.AddWithValue("$group", entry.GroupId ?? Guid.NewGuid().ToString("N"));
            var previous = await ReadEntryAsync(id, transaction, cancellationToken).ConfigureAwait(false);
            var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            if (updated)
            {
                // Delta the buckets instead of rebuilding every period on a single edit.
                if (previous is not null) await ApplyDeltaAsync(transaction, previous, -1, cancellationToken).ConfigureAwait(false);
                await ApplyDeltaAsync(transaction, entry, 1, cancellationToken).ConfigureAwait(false);
            }
            transaction.Commit();
            return updated;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<bool> HasGroupAsync(string groupId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return false;
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "SELECT 1 FROM journal_entries WHERE group_id = $group LIMIT 1;";
            command.Parameters.AddWithValue("$group", groupId);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    /// <summary>
    /// Number of legs already stored for a group. CSV import uses this count instead of the
    /// boolean <see cref="HasGroupAsync"/> so a group left partial by a crash is completed
    /// rather than skipped as though it were whole.
    /// </summary>
    public async Task<int> CountGroupEntriesAsync(string groupId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return 0;
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM journal_entries WHERE group_id = $group;";
            command.Parameters.AddWithValue("$group", groupId);
            return (int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<int> DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(groupId))
            throw new ArgumentException("A group id is required; legacy rows must be migrated first.", nameof(groupId));
        using var writeLease = await EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            var removed = new List<JournalEntryInput>();
            await using (var select = _db.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT ts_ms, session_id, character_name, kind, item_id, quantity,
                           realized_silver, projected_silver, note, group_id
                    FROM journal_entries WHERE group_id = $group;
                    """;
                select.Parameters.AddWithValue("$group", groupId);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    removed.Add(new JournalEntryInput(
                        reader.GetString(3), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
                        reader.GetString(2), reader.GetString(1), reader.GetString(4), Number(reader, 5),
                        Number(reader, 6), Number(reader, 7), reader.GetString(8), reader.GetString(9)));
            }
            await using var command = _db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM journal_entries WHERE group_id = $group";
            command.Parameters.AddWithValue("$group", groupId);
            var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            foreach (var entry in removed)
                await ApplyDeltaAsync(transaction, entry, -1, cancellationToken).ConfigureAwait(false);
            transaction.Commit();
            return deleted;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private async Task<string> ResolveKeyAsync(
        JournalPeriod period, string? key, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(key)) return key;
        if (period != JournalPeriod.Session)
            return JournalPeriods.KeyFor(period, DateTimeOffset.UtcNow, "");

        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "SELECT session_id FROM journal_entries ORDER BY ts_ms DESC LIMIT 1";
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value as string ?? "";
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private static (string Where, List<(string Name, object Value)>) WhereClause(
        JournalPeriod period, string key, string? characterName, string? kind = null, string? session = null)
    {
        var parameters = new List<(string, object)>();
        var where = period switch
        {
            JournalPeriod.Session => "1 = 1",
            JournalPeriod.Month => "year = $year AND month = $month",
            JournalPeriod.Year => "year = $year",
            JournalPeriod.All => "1 = 1",
            _ => throw new ArgumentOutOfRangeException(nameof(period), period, "Unknown journal period.")
        };

        if (period == JournalPeriod.Month && DateTimeOffset.TryParseExact(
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

        if (session is not null)
        {
            where += " AND session_id = $session";
            parameters.Add(("$session", (object)session));
        }
        else if (period == JournalPeriod.Session && !string.IsNullOrEmpty(key))
        {
            where += " AND session_id = $session";
            parameters.Add(("$session", (object)key));
        }
        if (characterName is not null)
        {
            where += " AND character_name = $character";
            parameters.Add(("$character", (object)characterName));
        }
        if (kind is not null)
        {
            where += " AND kind = $kind";
            parameters.Add(("$kind", (object)kind));
        }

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

    

    /// <summary>Returns true when journal shape changed, forcing a bucket rebuild.</summary>
    private bool MigrateSchema()
    {
        // Apply the central downgrade guard here as well as on SqliteDatabase open. It is
        // idempotent: a legacy file (user_version 0) is stamped to the current version and
        // a file written by a newer build is refused before any migration SQL runs. Every
        // other store composes SqliteDatabase and gets the same protection on open.
        _db.EnsureSchemaVersion();

        var changed = false;

        // Column presence is read before the transaction opens: HasColumn builds its own
        // command, and every command enlisted below must carry the active transaction.
        var columns = new[]
        {
            ("character_name", "TEXT NOT NULL DEFAULT ''"),
            ("kind", "TEXT NOT NULL DEFAULT 'manual'"),
            ("realized_silver", "REAL NOT NULL DEFAULT 0"),
            ("projected_silver", "REAL NOT NULL DEFAULT 0"),
            ("group_id", "TEXT NOT NULL DEFAULT ''")
        };
        var missing = new List<(string Name, string Definition)>();
        foreach (var (name, definition) in columns)
            if (!_db.HasColumn("journal_entries", name)) missing.Add((name, definition));
        var replaceTotals = !_db.HasColumn("journal_period_totals", "character_name");

        // ALTERs, the silver healing and every other repair share ONE transaction. A
        // crash or a forced failure mid-migration rolls the column additions, the
        // backfill and its marker back together. The user_version stamp made at open
        // is NOT part of this transaction and intentionally survives a later rollback.
        using var transaction = _db.Connection.BeginTransaction();

        // Finding 1: the legacy character backfill correlates every entry against
        // journal_sessions by session_id, but the table only had a composite
        // (character_name, session_id) key, forcing a scan per row (6.2 s at 100k).
        // An idempotent single-column index turns that into an index seek. Kept in
        // the migration path so every open of a legacy database repairs it.
        using (var sessionIndex = _db.CreateCommand())
        {
            sessionIndex.Transaction = transaction;
            sessionIndex.CommandText =
                "CREATE INDEX IF NOT EXISTS ix_journal_sessions_session_id ON journal_sessions(session_id);";
            sessionIndex.ExecuteNonQuery();
        }

        var addedCharacter = false;
        foreach (var (name, definition) in missing)
        {
            using var add = _db.CreateCommand();
            add.Transaction = transaction;
            add.CommandText = $"ALTER TABLE journal_entries ADD COLUMN {name} {definition}";
            add.ExecuteNonQuery();
            changed = true;
            if (name == "character_name") addedCharacter = true;
        }

        // A legacy row kept its money only in profit; the silver columns default to 0.
        // The heal runs once, recorded by a durable journal_meta marker so a database
        // migrated by an older build (columns present, buckets_built='1', all-zero
        // silver) is still repaired. The marker also stops a later open from re-healing
        // a leg that somebody deliberately set to 0 through direct SQL: once the marker
        // is '1' the predicates are never evaluated again. Each leg is rewritten only
        // while it is still 0 and profit carries money, so a half-migrated database keeps
        // its existing values. ExecuteNonQuery's row count forces a bucket rebuild only
        // when rows were actually modified. The marker and the heal share the migration
        // transaction, so a failed migration leaves neither applied.
        using (var metaInit = _db.CreateCommand())
        {
            metaInit.Transaction = transaction;
            metaInit.CommandText = """
                CREATE TABLE IF NOT EXISTS journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT OR IGNORE INTO journal_meta(name, value) VALUES ('silver_healed', '0');
                """;
            metaInit.ExecuteNonQuery();
        }
        var healSilver = false;
        using (var marker = _db.CreateCommand())
        {
            marker.Transaction = transaction;
            marker.CommandText = "SELECT value FROM journal_meta WHERE name = 'silver_healed'";
            healSilver = !string.Equals(marker.ExecuteScalar() as string, "1", StringComparison.Ordinal);
        }
        if (healSilver)
        {
            using (var realized = _db.CreateCommand())
            {
                realized.Transaction = transaction;
                realized.CommandText = """
                    UPDATE journal_entries SET realized_silver = COALESCE(profit, 0)
                    WHERE basis = 'Realized'
                      AND COALESCE(realized_silver, 0) = 0
                      AND COALESCE(profit, 0) <> 0;
                    """;
                if (realized.ExecuteNonQuery() > 0) changed = true;
            }
            using (var projected = _db.CreateCommand())
            {
                projected.Transaction = transaction;
                projected.CommandText = """
                    UPDATE journal_entries SET projected_silver = COALESCE(profit, 0)
                    WHERE basis = 'Projected'
                      AND COALESCE(projected_silver, 0) = 0
                      AND COALESCE(profit, 0) <> 0;
                    """;
                if (projected.ExecuteNonQuery() > 0) changed = true;
            }
            using (var healed = _db.CreateCommand())
            {
                healed.Transaction = transaction;
                healed.CommandText = "UPDATE journal_meta SET value = '1' WHERE name = 'silver_healed'";
                healed.ExecuteNonQuery();
            }
        }

        // Normalize once: NULL and '' must be the same value for every filter,
        // backfill, orphan predicate and bucket rebuild.
        using (var normalize = _db.CreateCommand())
        {
            normalize.Transaction = transaction;
            normalize.CommandText = """
                UPDATE journal_entries SET character_name = '' WHERE character_name IS NULL;
                UPDATE journal_entries SET session_id = '' WHERE session_id IS NULL;
                UPDATE journal_sessions SET session_id = '' WHERE session_id IS NULL;
                """;
            normalize.ExecuteNonQuery();
        }

        // Legacy rows can carry NULL numbers even when the silver columns already
        // exist. Typed detail reads and the bucket aggregates require real numbers,
        // so normalize them to 0 during migration. The WHERE keeps a clean database
        // a no-op instead of rewriting every row on every open.
        using (var numbers = _db.CreateCommand())
        {
            numbers.Transaction = transaction;
            numbers.CommandText = """
                UPDATE journal_entries SET
                    quantity = COALESCE(quantity, 0),
                    revenue = COALESCE(revenue, 0),
                    cost = COALESCE(cost, 0),
                    profit = COALESCE(profit, 0),
                    realized_silver = COALESCE(realized_silver, 0),
                    projected_silver = COALESCE(projected_silver, 0)
                WHERE quantity IS NULL OR revenue IS NULL OR cost IS NULL OR profit IS NULL
                   OR realized_silver IS NULL OR projected_silver IS NULL;
                """;
            numbers.ExecuteNonQuery();
        }

        // A completed one-off resolution pass is recorded here. Without the marker a
        // database whose empty-character rows can never resolve paid the probe (and,
        // before the direct index-backed predicate, a correlated scan) on every open;
        // the worker sets the same marker after a successful UPDATE. A fresh database
        // with no empty rows is deliberately left unmarked so a later open can still
        // resolve rows added in the meantime (see HasEmptyCharacterRows).
        using (var metaInit = _db.CreateCommand())
        {
            metaInit.Transaction = transaction;
            metaInit.CommandText = """
                INSERT OR IGNORE INTO journal_meta(name, value) VALUES ('backfill_scanned', '0');
                """;
            metaInit.ExecuteNonQuery();
        }
        var backfillScanned = false;
        using (var marker = _db.CreateCommand())
        {
            marker.Transaction = transaction;
            marker.CommandText = "SELECT value FROM journal_meta WHERE name = 'backfill_scanned'";
            backfillScanned = string.Equals(marker.ExecuteScalar() as string, "1", StringComparison.Ordinal);
        }

        // The legacy character backfill moves rows between owners, so it must finish
        // before the bucket rebuild aggregates. Run it on a worker, not here on the
        // calling (UI) thread. Only rows that can actually resolve are flagged: a row
        // with no session (or a NULL-only/ambiguous id) never matches this probe and is
        // skipped on every later open instead of repeating the 6 s scan forever.
        // Ambiguous ids stay empty and a non-empty session character still wins,
        // exactly as the preserved BackfillSql has always done.
        _backfillPending = addedCharacter || (!backfillScanned && HasResolvableEmptyRows(transaction));
        if (!_backfillPending && !backfillScanned && HasEmptyCharacterRows(transaction))
        {
            // Empties were examined and none could resolve: record the completed pass
            // in the same migration transaction so no later open probes them again.
            using var scanned = _db.CreateCommand();
            scanned.Transaction = transaction;
            scanned.CommandText = "UPDATE journal_meta SET value = '1' WHERE name = 'backfill_scanned'";
            scanned.ExecuteNonQuery();
        }

        // Buckets are rebuilt from entries at startup, so the old table can simply be replaced.
        if (replaceTotals)
        {
            using var replace = _db.CreateCommand();
            replace.Transaction = transaction;
            replace.CommandText = """
                DROP TABLE IF EXISTS journal_period_totals;
                CREATE TABLE journal_period_totals (
                    period        TEXT NOT NULL,
                    period_key    TEXT NOT NULL,
                    basis         TEXT NOT NULL,
                    character_name TEXT NOT NULL DEFAULT '',
                    entries       INTEGER NOT NULL,
                    profit        REAL NOT NULL,
                    revenue       REAL NOT NULL,
                    cost          REAL NOT NULL,
                    updated_ts_ms INTEGER NOT NULL,
                    PRIMARY KEY (period, period_key, basis, character_name)
                );
                CREATE INDEX IF NOT EXISTS ix_journal_totals_character
                    ON journal_period_totals(character_name, period, period_key);
                """;
            replace.ExecuteNonQuery();
            changed = true;
        }

        using var totals = _db.CreateCommand();
        totals.Transaction = transaction;
        totals.CommandText = """
            CREATE TABLE IF NOT EXISTS journal_period_totals (
                period        TEXT NOT NULL,
                period_key    TEXT NOT NULL,
                basis         TEXT NOT NULL,
                character_name TEXT NOT NULL DEFAULT '',
                entries       INTEGER NOT NULL,
                profit        REAL NOT NULL,
                revenue       REAL NOT NULL,
                cost          REAL NOT NULL,
                updated_ts_ms INTEGER NOT NULL,
                PRIMARY KEY (period, period_key, basis, character_name)
            );
            CREATE INDEX IF NOT EXISTS ix_journal_totals_character
                ON journal_period_totals(character_name, period, period_key);
            """;
        totals.ExecuteNonQuery();
        using var groupIndex = _db.CreateCommand();
        groupIndex.Transaction = transaction;
        groupIndex.CommandText = """
            CREATE INDEX IF NOT EXISTS ix_journal_group ON journal_entries(group_id);
            CREATE INDEX IF NOT EXISTS ix_journal_character_ts ON journal_entries(character_name, ts_ms);
            CREATE INDEX IF NOT EXISTS ix_journal_character_session ON journal_entries(character_name, session_id);
            """;
        groupIndex.ExecuteNonQuery();

        transaction.Commit();
        return changed;
    }

    private static string Text(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);

    /// <summary>A legacy NULL number is 0, never a NULL reaching a typed Get call.</summary>
    private static double Number(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : reader.GetDouble(ordinal);


    private static string Format(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <summary>
    /// Rebuilds one Realized and one Projected bucket per period/character. Both silver
    /// figures live on every row, so a restart (this runs on open) cannot lose either
    /// basis the way grouping by the row's single 'basis' column used to.
    /// </summary>
    private const string RebuildSql = """
        DELETE FROM journal_period_totals;

        WITH bases(basis) AS (VALUES ('Realized'), ('Projected'))
        INSERT INTO journal_period_totals(period, period_key, basis, character_name, entries, profit, revenue, cost, updated_ts_ms)
        SELECT 'session', COALESCE(session_id, ''), b.basis, COALESCE(character_name, ''),
               SUM(CASE WHEN (b.basis = 'Realized' AND realized_silver <> 0)
                              OR (b.basis = 'Projected' AND projected_silver <> 0) THEN 1 ELSE 0 END),
               SUM(CASE WHEN b.basis = 'Realized' THEN realized_silver ELSE projected_silver END),
               SUM(CASE WHEN b.basis = 'Realized' THEN realized_silver ELSE 0 END),
               SUM(CASE WHEN b.basis = 'Projected' THEN projected_silver ELSE 0 END),
               MAX(ts_ms)
        FROM journal_entries CROSS JOIN bases b
        GROUP BY COALESCE(session_id, ''), COALESCE(character_name, ''), b.basis;

        WITH bases(basis) AS (VALUES ('Realized'), ('Projected'))
        INSERT INTO journal_period_totals(period, period_key, basis, character_name, entries, profit, revenue, cost, updated_ts_ms)
        SELECT 'month', printf('%04d-%02d', year, month), b.basis, COALESCE(character_name, ''),
               SUM(CASE WHEN (b.basis = 'Realized' AND realized_silver <> 0)
                              OR (b.basis = 'Projected' AND projected_silver <> 0) THEN 1 ELSE 0 END),
               SUM(CASE WHEN b.basis = 'Realized' THEN realized_silver ELSE projected_silver END),
               SUM(CASE WHEN b.basis = 'Realized' THEN realized_silver ELSE 0 END),
               SUM(CASE WHEN b.basis = 'Projected' THEN projected_silver ELSE 0 END),
               MAX(ts_ms)
        FROM journal_entries CROSS JOIN bases b
        GROUP BY year, month, COALESCE(character_name, ''), b.basis;

        WITH bases(basis) AS (VALUES ('Realized'), ('Projected'))
        INSERT INTO journal_period_totals(period, period_key, basis, character_name, entries, profit, revenue, cost, updated_ts_ms)
        SELECT 'year', printf('%04d', year), b.basis, COALESCE(character_name, ''),
               SUM(CASE WHEN (b.basis = 'Realized' AND realized_silver <> 0)
                              OR (b.basis = 'Projected' AND projected_silver <> 0) THEN 1 ELSE 0 END),
               SUM(CASE WHEN b.basis = 'Realized' THEN realized_silver ELSE projected_silver END),
               SUM(CASE WHEN b.basis = 'Realized' THEN realized_silver ELSE 0 END),
               SUM(CASE WHEN b.basis = 'Projected' THEN projected_silver ELSE 0 END),
               MAX(ts_ms)
        FROM journal_entries CROSS JOIN bases b
        GROUP BY year, COALESCE(character_name, ''), b.basis;

        WITH bases(basis) AS (VALUES ('Realized'), ('Projected'))
        INSERT INTO journal_period_totals(period, period_key, basis, character_name, entries, profit, revenue, cost, updated_ts_ms)
        SELECT 'all', 'all', b.basis, COALESCE(character_name, ''),
               SUM(CASE WHEN (b.basis = 'Realized' AND realized_silver <> 0)
                              OR (b.basis = 'Projected' AND projected_silver <> 0) THEN 1 ELSE 0 END),
               SUM(CASE WHEN b.basis = 'Realized' THEN realized_silver ELSE projected_silver END),
               SUM(CASE WHEN b.basis = 'Realized' THEN realized_silver ELSE 0 END),
               SUM(CASE WHEN b.basis = 'Projected' THEN projected_silver ELSE 0 END),
               MAX(ts_ms)
        FROM journal_entries CROSS JOIN bases b
        GROUP BY COALESCE(character_name, ''), b.basis;
        """;

    public async ValueTask DisposeAsync()
    {
        var backfill = BackfillTask;
        if (backfill is not null && !backfill.IsCompleted)
        {
            // The backfill owns its own WAL connection and write-gate lease; never
            // dispose the gate or main connection out from under a live worker.
            try { await backfill.WaitAsync(RebuildDisposeTimeout).ConfigureAwait(false); }
            catch (Exception) { /* a failed/cancelled backfill is not fatal */ }
            if (!backfill.IsCompleted)
            {
                // Never abandon a live worker: its abandoned connection keeps the DB file
                // locked (tests and shutdown then cannot delete/replace the store). Ask it
                // to stop, give it a short chance to unwind, then release our own handles.
                CancellationTokenSource? pendingBackfillCts;
                lock (_backfillSync) pendingBackfillCts = _backfillCts;
                pendingBackfillCts?.Cancel();
                try { await backfill.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch (Exception) { }
            }
        }

        var rebuild = BucketBuildTask;
        if (rebuild is not null && !rebuild.IsCompleted)
        {
            // The worker owns its own WAL connection and can take 2.6-6.1 s for a
            // 100k-entry rebuild. Wait with a bounded but sufficient budget: the old
            // 5 s wait expired while the worker was still running, then disposed the
            // gate and connection underneath it.
            try { await rebuild.WaitAsync(RebuildDisposeTimeout).ConfigureAwait(false); }
            catch (Exception) { /* a failed/cancelled shutdown rebuild is not fatal */ }

            if (!rebuild.IsCompleted)
            {
                // Still running after the grace period: ask the worker to stop via its
                // linked token and give it a second, shorter chance to unwind and
                // release the write gate. Abandon disposal rather than free the file
                // while a worker can still write to it.
                CancellationTokenSource? cts;
                lock (_bucketBuildSync) cts = _rebuildCts;
                cts?.Cancel();
                try { await rebuild.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch (Exception) { }
            }
        }
        // Both workers have been asked to stop and given a bounded chance to unwind.
        // Regardless of their final state, release our handles: a cancelled worker owns
        // its own connection, and leaving the main DB open only strands the file for
        // the next open, restore or test cleanup.
        _writeGate.Dispose();
        await _db.DisposeAsync().ConfigureAwait(false);
        CancellationTokenSource? backfillCts;
        lock (_backfillSync)
        {
            backfillCts = _backfillCts;
            _backfillCts = null;
        }
        backfillCts?.Dispose();
        CancellationTokenSource? rebuildCts;
        lock (_bucketBuildSync)
        {
            rebuildCts = _rebuildCts;
            _rebuildCts = null;
        }
        rebuildCts?.Dispose();
    }
}
