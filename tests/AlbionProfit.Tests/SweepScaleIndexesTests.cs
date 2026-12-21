using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;

using Microsoft.Data.Sqlite;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Serialises this class with every other test collection: it owns a static seam
/// (BackfillCommitHook) and, like PerfJournalTests' RebuildCommitHook seam, must not
/// overlap another test that saves/sets/restores it.
/// </summary>
[CollectionDefinition("SweepScaleIndexes", DisableParallelization = true)]
public sealed class SweepScaleIndexesCollection { }

/// <summary>
/// Scale regressions: (finding 1) the legacy character_name backfill used a
/// correlated subquery with no index on journal_sessions(session_id) and ran
/// synchronously on the constructor's UI thread for 6.2 s at 100k rows, repeating
/// on every open while unresolvable rows remained; (finding 4) the hourly market
/// prune filters fresh_until_ms alone, which the (server, fresh_until_ms) indexes
/// cannot serve.
/// </summary>
[Collection("SweepScaleIndexes")]
public sealed class SweepScaleIndexesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("Repo root not found.");
        }
    }

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    private static string NewDb() =>
        Path.Combine(Path.GetTempPath(), $"albionprofit-sweep-indexes-{Guid.NewGuid():N}.db");

    private static void CleanupDb(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(path + suffix); }
            catch (IOException) { /* WAL handle may linger briefly */ }
    }

    /// <summary>
    /// A legacy-shaped, file-backed journal with the modern column set already in
    /// place: no column migration or marker change forces a rebuild on its own, so
    /// only the backfill can move rows. Resolvable rows use sessions s1..sN; the
    /// optional orphan row has no matching session and can never resolve.
    /// </summary>
    private static void CreateLegacyJournalDb(
        string path, int resolvableRows, int sessions, bool includeUnresolvable)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE journal_entries (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ts_ms INTEGER NOT NULL, ts_iso TEXT NOT NULL, session_id TEXT NOT NULL,
                    character_name TEXT NOT NULL DEFAULT '', year INTEGER NOT NULL, month INTEGER NOT NULL,
                    module TEXT NOT NULL, item_id TEXT NOT NULL DEFAULT '', basis TEXT NOT NULL,
                    quantity REAL NOT NULL DEFAULT 0, revenue REAL NOT NULL DEFAULT 0, cost REAL NOT NULL DEFAULT 0,
                    profit REAL NOT NULL, note TEXT NOT NULL DEFAULT '', kind TEXT NOT NULL DEFAULT 'manual',
                    realized_silver REAL NOT NULL DEFAULT 0, projected_silver REAL NOT NULL DEFAULT 0,
                    group_id TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE journal_sessions (
                    character_name TEXT NOT NULL, session_id TEXT NOT NULL, started_utc TEXT NOT NULL,
                    closed_utc TEXT, PRIMARY KEY(character_name, session_id)
                );
                CREATE TABLE journal_period_totals (
                    period TEXT NOT NULL, period_key TEXT NOT NULL, basis TEXT NOT NULL,
                    character_name TEXT NOT NULL DEFAULT '', entries INTEGER NOT NULL, profit REAL NOT NULL,
                    revenue REAL NOT NULL, cost REAL NOT NULL, updated_ts_ms INTEGER NOT NULL,
                    PRIMARY KEY(period, period_key, basis, character_name)
                );
                CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                """;
            command.ExecuteNonQuery();
        }

        if (sessions > 0)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < $n)
                INSERT INTO journal_sessions(character_name, session_id, started_utc)
                SELECT 'Char' || n, 's' || n, '2025-01-01T00:00:00Z' FROM seq;
                """;
            command.Parameters.AddWithValue("$n", sessions);
            command.ExecuteNonQuery();
        }

        if (resolvableRows > 0)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < $n)
                INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                    module, item_id, basis, profit, kind, realized_silver, group_id)
                SELECT 1735689600000 + n, '2025-01-01T00:00:00Z', 's' || ((n % $sessions) + 1), '',
                    2025, 1, 'manual', 'T4_CLOTH', 'Realized', 1, 'manual', 1, 'g' || n
                FROM seq;
                """;
            command.Parameters.AddWithValue("$n", resolvableRows);
            command.Parameters.AddWithValue("$sessions", Math.Max(sessions, 1));
            command.ExecuteNonQuery();
        }

        if (includeUnresolvable)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                    module, item_id, basis, profit, kind, realized_silver, group_id)
                VALUES (1735689600000, '2025-01-01T00:00:00Z', 'orphan-session', '', 2025, 1,
                    'manual', 'T4_CLOTH', 'Realized', 1, 'manual', 1, 'orphan-g');
                """;
            command.ExecuteNonQuery();
        }
    }

    // ---- Finding 1: session_id index + off-thread one-shot backfill -------------

    [Fact]
    public void BackfillIndexAndWorkerPathArePresent()
    {
        var source = Source("Journal", "JournalStore.cs");
        // Idempotent single-column index the correlated subqueries can seek on.
        Assert.Contains(
            "CREATE INDEX IF NOT EXISTS ix_journal_sessions_session_id ON journal_sessions(session_id)",
            source);
        // Completion task the rebuild/read paths await.
        Assert.Contains("public Task? BackfillTask", source);
        Assert.Contains("Task.Run(() => BackfillOnWorkerAsync(token)", source);
        Assert.Contains("if (backfill is not null) await backfill.ConfigureAwait(false);", source);
        // Pending predicate is restricted to resolvable rows; the old synchronous
        // UPDATE (and its "changed = true" bookkeeping) is gone from MigrateSchema.
        Assert.Contains("HasResolvableEmptyRows(transaction)", source);
        Assert.DoesNotContain("if (backfill.ExecuteNonQuery() > 0) changed = true;", source);
    }

    [Fact]
    public async Task BackfillRunsOnWorkerAndResolvesLegacyCharacters()
    {
        const int rows = 2000;
        const int sessions = 50;
        var path = NewDb();
        CreateLegacyJournalDb(path, rows, sessions, includeUnresolvable: true);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prior = JournalStore.BackfillCommitHook;
        JournalStore.BackfillCommitHook = dbPath =>
        {
            if (!string.Equals(dbPath, path, StringComparison.Ordinal)) return;
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult(); // pause the worker before the UPDATE
        };
        JournalStore? store = null;
        try
        {
            // The hook blocks the backfill worker. If the constructor still ran the
            // UPDATE on its own thread it would never return; this bounded wait proves
            // the work was handed off to a worker thread.
            var constructor = Task.Run(() => store = new JournalStore(path));
            await constructor.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotNull(store!.BackfillTask);
            Assert.False(store.BackfillTask!.IsCompleted);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            release.TrySetResult();
            await store.BackfillTask.WaitAsync(TimeSpan.FromSeconds(20));

            using var check = new SqliteConnection($"Data Source={path};Pooling=False");
            check.Open();
            using var command = check.CreateCommand();
            // Every resolvable legacy row took its session's non-empty character.
            command.CommandText =
                "SELECT COUNT(*) FROM journal_entries WHERE character_name <> '' AND session_id LIKE 's%'";
            Assert.Equal(rows, Convert.ToInt64(command.ExecuteScalar()));
            command.CommandText =
                "SELECT COUNT(*) FROM journal_entries WHERE character_name = '' AND session_id LIKE 's%'";
            Assert.Equal(0L, Convert.ToInt64(command.ExecuteScalar()));
            // The orphan row was skipped, never guessed.
            command.CommandText =
                "SELECT COUNT(*) FROM journal_entries WHERE character_name = '' AND session_id = 'orphan-session'";
            Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar()));
            // The migration path created the index even on this legacy-shaped file.
            command.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' " +
                "AND name = 'ix_journal_sessions_session_id'";
            Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar()));

            // Summary waits for backfill + rebuild, so the moved character is visible.
            var alice = await store.GetSummaryAsync(JournalPeriod.All, "all", "Char1");
            Assert.True(alice.Entries > 0);
        }
        finally
        {
            JournalStore.BackfillCommitHook = prior;
            release.TrySetResult(); // unblock the worker even if an assertion failed
            if (store is not null) await store.DisposeAsync();
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task UnresolvableRowsAreSkippedAndNotRetriedOnReopen()
    {
        var path = NewDb();
        CreateLegacyJournalDb(path, resolvableRows: 0, sessions: 0, includeUnresolvable: true);
        try
        {
            await using (var first = new JournalStore(path))
            {
                // No resolvable row exists, so no backfill worker is scheduled at all.
                Assert.Null(first.BackfillTask);
            }

            await using (var second = new JournalStore(path))
            {
                Assert.Null(second.BackfillTask); // a later open does not redo the scan
                var row = Assert.Single(await second.QueryDetailedAsync(session: "orphan-session"));
                Assert.Equal("", row.CharacterId);
            }
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task BackfillPreservesAmbiguityAndForcesBucketRebuild()
    {
        var path = NewDb();
        try
        {
            using (var raw = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ts_ms INTEGER NOT NULL, ts_iso TEXT NOT NULL, session_id TEXT NOT NULL,
                        character_name TEXT NOT NULL DEFAULT '', year INTEGER NOT NULL, month INTEGER NOT NULL,
                        module TEXT NOT NULL, item_id TEXT NOT NULL DEFAULT '', basis TEXT NOT NULL,
                        quantity REAL NOT NULL DEFAULT 0, revenue REAL NOT NULL DEFAULT 0, cost REAL NOT NULL DEFAULT 0,
                        profit REAL NOT NULL, note TEXT NOT NULL DEFAULT '', kind TEXT NOT NULL DEFAULT 'manual',
                        realized_silver REAL NOT NULL DEFAULT 0, projected_silver REAL NOT NULL DEFAULT 0,
                        group_id TEXT NOT NULL DEFAULT ''
                    );
                    CREATE TABLE journal_sessions (
                        character_name TEXT NOT NULL, session_id TEXT NOT NULL, started_utc TEXT NOT NULL,
                        closed_utc TEXT, PRIMARY KEY(character_name, session_id)
                    );
                    CREATE TABLE journal_period_totals (
                        period TEXT NOT NULL, period_key TEXT NOT NULL, basis TEXT NOT NULL,
                        character_name TEXT NOT NULL DEFAULT '', entries INTEGER NOT NULL, profit REAL NOT NULL,
                        revenue REAL NOT NULL, cost REAL NOT NULL, updated_ts_ms INTEGER NOT NULL,
                        PRIMARY KEY(period, period_key, basis, character_name)
                    );
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                    INSERT INTO journal_sessions VALUES ('Alice', 'solo', '2025-01-01T00:00:00Z', NULL);
                    INSERT INTO journal_sessions VALUES ('Alice', 'shared', '2025-01-01T00:00:00Z', NULL);
                    INSERT INTO journal_sessions VALUES ('Bob', 'shared', '2025-01-01T00:00:00Z', NULL);
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, year, month, module, basis,
                        profit, realized_silver, group_id)
                    VALUES (1735689600000, '2025-01-01T00:00:00Z', 'solo', 2025, 1, 'manual',
                        'Realized', 100, 100, 'g1'),
                           (1735689600000, '2025-01-01T00:00:00Z', 'shared', 2025, 1, 'manual',
                        'Realized', 50, 50, 'g2');
                    INSERT INTO journal_period_totals(period, period_key, basis, character_name,
                        entries, profit, revenue, cost, updated_ts_ms)
                    VALUES ('all', 'all', 'Realized', '', 2, 150, 0, 0, 1735689600000);
                    """;
                command.ExecuteNonQuery();
            }

            await using (var store = new JournalStore(path))
            {
                var solo = Assert.Single(await store.QueryDetailedAsync(session: "solo"));
                Assert.Equal("Alice", solo.CharacterId);

                // An id shared by two characters stays un-attributed.
                var shared = Assert.Single(await store.QueryDetailedAsync(session: "shared"));
                Assert.Equal("", shared.CharacterId);

                // The backfill moved a row, so the bucket rebuild (which awaits it)
                // places the profit under the resolved character, not under ''.
                var alice = await store.GetSummaryAsync(JournalPeriod.All, "all", "Alice");
                Assert.Equal(1, alice.Entries);
                Assert.Equal(100, alice.RealizedProfit, 3);
                var empty = await store.GetSummaryAsync(JournalPeriod.All, "all", "");
                Assert.Equal(1, empty.Entries);
                Assert.Equal(50, empty.RealizedProfit, 3);
            }
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- Finding 4: standalone fresh_until_ms prune indexes ---------------------

    [Fact]
    public async Task HourlyPruneIndexesExistAndAreUsedByTheQueryPlanner()
    {
        var marketSource = Source("Data", "MarketStore.cs");
        Assert.Contains(
            "CREATE INDEX IF NOT EXISTS ix_market_quotes_fresh_ms ON market_quotes(fresh_until_ms)",
            marketSource);
        Assert.Contains(
            "CREATE INDEX IF NOT EXISTS ix_market_freshness_fresh_ms ON market_freshness(fresh_until_ms)",
            marketSource);

        var path = NewDb();
        try
        {
            await using (var store = new MarketStore(path, new FakeTimeSource(Now)))
            {
                // Constructor creates both tables and the idempotent indexes.
                Assert.NotNull(store);
            }

            using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                // Steer the planner toward the index: many fresh rows, few expired.
                command.CommandText = """
                    WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 5000)
                    INSERT INTO market_quotes(server, item_id, location, quality, observed_utc, source, fresh_until_ms)
                        SELECT 'europe', 'T4_CLOTH' || n, 'Bridgewatch', 1, '2025-01-01T00:00:00Z', 'test', 9999999999999 FROM seq;
                    INSERT INTO market_quotes(server, item_id, location, quality, observed_utc, source, fresh_until_ms)
                        VALUES ('europe', 'OLD', 'Bridgewatch', 1, '2025-01-01T00:00:00Z', 'test', 100);
                    WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 5000)
                    INSERT INTO market_freshness(server, item_id, location, quality, fresh_until_ms, source)
                        SELECT 'europe', 'T4_CLOTH' || n, 'Bridgewatch', 1, 9999999999999, 'test' FROM seq;
                    INSERT INTO market_freshness(server, item_id, location, quality, fresh_until_ms, source)
                        VALUES ('europe', 'OLD', 'Bridgewatch', 1, 100, 'test');
                    ANALYZE;
                    """;
                command.ExecuteNonQuery();
            }

            var quotesPlan = Explain(connection, "DELETE FROM market_quotes WHERE fresh_until_ms < 1000");
            Assert.Contains("ix_market_quotes_fresh_ms", string.Join(" | ", quotesPlan));
            var freshnessPlan = Explain(connection, "DELETE FROM market_freshness WHERE fresh_until_ms < 1000");
            Assert.Contains("ix_market_freshness_fresh_ms", string.Join(" | ", freshnessPlan));

            // Indexes survive a reopen (idempotent CREATE IF NOT EXISTS).
            using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN " +
                    "('ix_market_quotes_fresh_ms', 'ix_market_freshness_fresh_ms')";
                Assert.Equal(2L, Convert.ToInt64(command.ExecuteScalar()));
            }
        }
        finally
        {
            CleanupDb(path);
        }
    }

    private static IReadOnlyList<string> Explain(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        using var reader = command.ExecuteReader();
        var plan = new List<string>();
        while (reader.Read()) plan.Add(reader.GetString(3));
        return plan;
    }
}
