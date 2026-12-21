using System.Diagnostics;
using System.Reflection;

using AlbionProfit.App.Journal;

using Microsoft.Data.Sqlite;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Confirms the four journal-backfill findings: the correlated subqueries seek
/// ix_journal_sessions_session_id, a completed "nothing resolvable" pass is never
/// repeated, DisposeAsync never frees the gate under a live backfill, and the KPI
/// reader awaits the backfill like the other readers do.
/// </summary>
/// <remarks>
/// BackfillCommitHook is a static seam shared with SweepScaleIndexesTests, so this
/// class joins that non-parallel collection and saves/restores the hook and the
/// probe counter around every test that touches them.
/// </remarks>
[Collection("SweepScaleIndexes")]
public sealed class ConfirmJournalBackfillTests
{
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
        Path.Combine(Path.GetTempPath(), $"albionprofit-confirm-backfill-{Guid.NewGuid():N}.db");

    private static void CleanupDb(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(path + suffix); }
            catch (IOException) { /* WAL handle may linger briefly */ }
    }

    /// <summary>
    /// A legacy-shaped, file-backed journal with the modern column set and a
    /// buckets_built='1' marker: no column migration or marker change forces a
    /// rebuild, so only the character backfill can move rows. The optional resolvable
    /// row uses session 'solo' owned by 'Alice'; orphan rows have no session at all.
    /// </summary>
    private static void CreateDb(string path, bool includeResolvable, int orphanRows)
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
                CREATE INDEX ix_journal_sessions_session_id ON journal_sessions(session_id);
                CREATE INDEX ix_journal_character_ts ON journal_entries(character_name, ts_ms);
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

        if (includeResolvable)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO journal_sessions(character_name, session_id, started_utc)
                    VALUES ('Alice', 'solo', '2025-01-01T00:00:00Z');
                INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                    module, item_id, basis, profit, realized_silver, group_id)
                VALUES (1735689600000, '2025-01-01T00:00:00Z', 'solo', '', 2025, 1,
                    'manual', 'T4_CLOTH', 'Realized', 100, 100, 'g1');
                """;
            command.ExecuteNonQuery();
        }

        if (orphanRows > 0)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < $n)
                INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                    module, item_id, basis, profit, realized_silver, group_id)
                SELECT 1735689600000 + n, '2025-01-01T00:00:00Z', 'orphan', '', 2025, 1,
                    'manual', 'T4_CLOTH', 'Realized', 1, 1, 'orphan-' || n FROM seq;
                """;
            command.Parameters.AddWithValue("$n", orphanRows);
            command.ExecuteNonQuery();
        }
    }

    private static string? ReadMeta(string path, string name)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM journal_meta WHERE name = $name";
        command.Parameters.AddWithValue("$name", name);
        return command.ExecuteScalar() as string;
    }

    // ---- Finding 3: both backfill subqueries must SEEK via the session index ----

    [Fact]
    public void BackfillSubqueriesSeekTheSessionIndex()
    {
        var source = Source("Journal", "JournalStore.cs");
        // Both the backfill UPDATE and the constructor-side probe compare the bare
        // column: COALESCE(s.session_id, '') forces a full scan SQLite cannot seek.
        Assert.Contains("WHERE s.session_id = journal_entries.session_id", source);
        Assert.Contains("WHERE s.session_id = e.session_id", source);
        Assert.DoesNotContain("COALESCE(s.session_id, '')", source);

        // EXPLAIN the real BackfillSql, not a hand-copied lookalike.
        var field = typeof(JournalStore).GetField(
            "BackfillSql", BindingFlags.NonPublic | BindingFlags.Static);
        var sql = Assert.IsType<string>(field!.GetValue(null));
        Assert.DoesNotContain("COALESCE(s.session_id", sql);

        var path = NewDb();
        try
        {
            CreateDb(path, includeResolvable: false, orphanRows: 0);
            using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            using (var seed = connection.CreateCommand())
            {
                seed.CommandText = """
                    WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 5000)
                    INSERT INTO journal_sessions(character_name, session_id, started_utc)
                        SELECT 'C' || n, 's' || n, '2025-01-01T00:00:00Z' FROM seq;
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                        module, basis, profit, realized_silver, group_id)
                    VALUES (1735689600000, '2025-01-01T00:00:00Z', 's1', '', 2025, 1,
                        'manual', 'Realized', 1, 1, 'g');
                    ANALYZE;
                    """;
                seed.ExecuteNonQuery();
            }

            using var explain = connection.CreateCommand();
            explain.CommandText = "EXPLAIN QUERY PLAN " + sql;
            using var reader = explain.ExecuteReader();
            var plan = new List<string>();
            while (reader.Read()) plan.Add(reader.GetString(3));

            // One seek for the character subquery and one for the COUNT(DISTINCT).
            Assert.Equal(2, plan.Count(line =>
                line.Contains("SEARCH s USING INDEX ix_journal_sessions_session_id")));
            Assert.False(plan.Any(line => line.Contains("SCAN s")), string.Join(" | ", plan));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- Finding 4: completed "nothing resolvable" pass is never repeated ----

    [Fact]
    public async Task UnresolvableRowsAreMarkedAndNotProbedOnReopen()
    {
        var source = Source("Journal", "JournalStore.cs");
        Assert.Contains("'backfill_scanned'", source);
        Assert.Contains("!backfillScanned && HasResolvableEmptyRows(transaction)", source);
        Assert.Contains("HasEmptyCharacterRows(transaction)", source);
        Assert.Contains("UPDATE journal_meta SET value = '1' WHERE name = 'backfill_scanned'", source);
        Assert.Contains("Interlocked.Increment(ref ResolvabilityProbeCount)", source);

        // 20k unresolvable rows used to cost ~39.6 s on every open (quadratic); the
        // index-backed probe and the marker keep both opens far below this bound.
        var path = NewDb();
        try
        {
            CreateDb(path, includeResolvable: false, orphanRows: 20000);

            Volatile.Write(ref JournalStore.ResolvabilityProbeCount, 0);
            var firstWatch = Stopwatch.StartNew();
            await using (var first = new JournalStore(path))
            {
                firstWatch.Stop();
                Assert.Null(first.BackfillTask);
                // The first open examines the rows once, on the constructor thread.
                Assert.Equal(1, Volatile.Read(ref JournalStore.ResolvabilityProbeCount));
                Assert.True(firstWatch.Elapsed < TimeSpan.FromSeconds(5),
                    $"first open took {firstWatch.Elapsed}");
            }
            Assert.Equal("1", ReadMeta(path, "backfill_scanned"));

            Volatile.Write(ref JournalStore.ResolvabilityProbeCount, 0);
            var secondWatch = Stopwatch.StartNew();
            await using (var second = new JournalStore(path))
            {
                secondWatch.Stop();
                Assert.Null(second.BackfillTask);
                // Marker path short-circuits the probe: no scan, no worker.
                Assert.Equal(0, Volatile.Read(ref JournalStore.ResolvabilityProbeCount));
                Assert.True(secondWatch.Elapsed < TimeSpan.FromSeconds(5),
                    $"second open took {secondWatch.Elapsed}");
            }
            // The unresolved rows stay untouched: no backfill ever guessed an owner.
            using var check = new SqliteConnection($"Data Source={path};Pooling=False");
            check.Open();
            using var count = check.CreateCommand();
            count.CommandText =
                "SELECT COUNT(*) FROM journal_entries WHERE session_id = 'orphan' AND character_name = ''";
            Assert.Equal(20000L, Convert.ToInt64(count.ExecuteScalar()));
        }
        finally
        {
            Volatile.Write(ref JournalStore.ResolvabilityProbeCount, 0);
            CleanupDb(path);
        }
    }

    // ---- Finding 7: DisposeAsync must not free the gate under a live backfill ----

    [Fact]
    public async Task DisposeCancelsLiveBackfillAndReleasesTheFile()
    {
        var source = Source("Journal", "JournalStore.cs");
        // Abandoning a live worker leaves its WAL connection holding the DB file, which
        // made unrelated tests fail to delete temp directories. Disposal must cancel it.
        Assert.Contains("pendingBackfillCts?.Cancel();", source);
        Assert.DoesNotContain("if (!backfill.IsCompleted) return;", source);

        var path = NewDb();
        CreateDb(path, includeResolvable: false, orphanRows: 1);
        JournalStore? store = null;
        CancellationTokenSource? injectedCts = null;
        try
        {
            store = new JournalStore(path);
            Assert.Null(store.BackfillTask);
            Assert.Null(store.BucketBuildTask);
            store.RebuildDisposeTimeout = TimeSpan.FromMilliseconds(150);

            injectedCts = new CancellationTokenSource();
            var pending = Task.Delay(Timeout.Infinite, injectedCts.Token);
            typeof(JournalStore).GetField("_backfillTask",
                BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(store, pending);
            typeof(JournalStore).GetField("_backfillCts",
                BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(store, injectedCts);

            var watch = Stopwatch.StartNew();
            await store.DisposeAsync();
            watch.Stop();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"dispose took {watch.Elapsed}");
            Assert.True(pending.IsCompleted); // cancelled so the worker unwound
            Assert.True(injectedCts.IsCancellationRequested);
        }
        finally
        {
            if (store is not null)
            {
                var field = typeof(JournalStore).GetField(
                    "_backfillTask", BindingFlags.NonPublic | BindingFlags.Instance);
                field?.SetValue(store, null);
                store.RebuildDisposeTimeout = TimeSpan.FromSeconds(15);
                try { await store.DisposeAsync(); }
                catch (Exception) { /* best-effort cleanup */ }
            }
            CleanupDb(path);
        }
    }

    // ---- Finding 8: the KPI reader must await the backfill as well ----

    [Fact]
    public async Task FullSummaryWaitsForBackfillAndReportsResolvedOwner()
    {
        var source = Source("Journal", "JournalStore.cs");
        var start = source.IndexOf("GetFullSummaryAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("public Task PruneClosedSessionsAsync", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var method = source[start..end];
        Assert.Contains("var backfill = BackfillTask;", method);
        Assert.Contains("if (backfill is not null) await backfill.ConfigureAwait(false);", method);

        var path = NewDb();
        CreateDb(path, includeResolvable: true, orphanRows: 0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prior = JournalStore.BackfillCommitHook;
        JournalStore.BackfillCommitHook = dbPath =>
        {
            if (!string.Equals(dbPath, path, StringComparison.Ordinal)) return;
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult(); // hold the worker before the UPDATE
        };
        JournalStore? store = null;
        try
        {
            store = new JournalStore(path);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(store.BackfillTask);

            var summaryTask = store.GetFullSummaryAsync(JournalPeriod.All, "all", "Alice");
            var first = await Task.WhenAny(summaryTask, Task.Delay(300));
            // Without the await the KPI read completed immediately with the empty owner.
            Assert.NotSame(summaryTask, first);

            release.TrySetResult();
            var summary = await summaryTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, summary.Count);
            Assert.Equal(100, summary.Realized, 3);
        }
        finally
        {
            JournalStore.BackfillCommitHook = prior;
            release.TrySetResult(); // unblock the worker even if an assertion failed
            if (store is not null) await store.DisposeAsync();
            CleanupDb(path);
        }
    }
}
