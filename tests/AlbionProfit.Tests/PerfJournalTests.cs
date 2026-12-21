using System.Diagnostics;

using AlbionProfit.App.Common;
using AlbionProfit.App.Journal;
using AlbionProfit.App.ViewModels;

using Microsoft.Data.Sqlite;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 19: RebuildCommitHook is a static seam also used by Wave9UiTests. An
/// opt-out collection runs to completion before or after every parallel
/// collection, so the two tests that save, set and restore the hook can never
/// overlap and overwrite each other mid-test. This is a test-only fix; the
/// store keeps its hook seam unchanged. This opt-out collection and the sibling
/// StaticAppServices opt-out collection never run in parallel with any other tests,
/// so a class belongs to only one of them (PerfJournalTests stays here).
/// </summary>
[CollectionDefinition("RebuildCommitHook", DisableParallelization = true)]
public sealed class RebuildCommitHookCollection { }

/// <summary>
/// Regression tests for the five journal performance findings (VM grid refresh,
/// year/month indexes, retention delta pruning, deferred post-migration rebuild and
/// streamed CSV export). Measured baselines live in the comments beside each fix;
/// every test also asserts that rows, totals and bytes are unchanged.
/// </summary>
[Collection("RebuildCommitHook")]
public sealed class PerfJournalTests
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
        Path.Combine(Path.GetTempPath(), $"albionprofit-perf-{Guid.NewGuid():N}.db");

    private static void CleanupDb(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(path + suffix); }
            catch (IOException) { /* WAL handle may linger briefly */ }
    }

    /// <summary>A bucket only a full rebuild would delete, used to prove delta pruning ran.</summary>
    private static void InsertSentinel(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO journal_period_totals(period, period_key, basis, character_name, "
            + "entries, profit, revenue, cost, updated_ts_ms) VALUES "
            + "('all', 'all', 'Projected', 'Sentinel', 1, 424242, 0, 0, 0)";
        command.ExecuteNonQuery();
    }

    private static bool SentinelExists(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM journal_period_totals WHERE character_name = 'Sentinel'";
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    private static JournalEntryInput Input(DateTimeOffset when, string session, string character,
        string item, double realized, double projected, string notes = "", string? group = null) =>
        new("manual", when, character, session, item, 1, realized, projected, notes,
            group ?? Guid.NewGuid().ToString("N"));

    // ---- Fix 2: grid refresh runs off the dispatcher, results unchanged ----

    [Fact]
    public async Task LoadPageWorkIsOffloadedAndReturnsIdenticalRowsAndSummary()
    {
        // Before: first Journal tab open ~1.25 s, later refreshes 0.3–1.05 s of UI
        // freeze. After: only Rows.ResetWith/status are marshalled to the dispatcher.
        var vmSource = Source("ViewModels", "JournalViewModel.cs");
        Assert.Contains("var query = BeginRefresh(VisibleLimit);", vmSource);
        Assert.Contains(
            "() => LoadPageAsync(AppServices.JournalService, filter, query.Limit, cancellationToken)",
            vmSource);
        Assert.Contains("Task.Run(", vmSource);

        await using var store = new JournalStore(":memory:");
        var service = new JournalService(store);
        for (var i = 0; i < 40; i++)
            await service.AddAsync(Input(Now.AddMinutes(i), "s1", "Alice", "T4_CLOTH", i + 1, 0));

        var filter = new JournalFilter(JournalPeriod.Year, "2026");
        var (rows, summary) = await JournalViewModel.LoadPageAsync(service, filter, 11);
        var expectedRows = await service.QueryAsync(filter, limit: 11);
        var expectedSummary = await service.SummaryAsync(filter);

        Assert.Equal(expectedRows, rows);
        Assert.Equal(expectedSummary, summary);
        Assert.Equal(11, rows.Count);
    }

    // ---- Fix 3: year/month covering indexes, identical filtered results ----

    [Fact]
    public async Task YearAndMonthIndexesExistAndFilteredPagesAreUnchanged()
    {
        // Before: year-filtered page 0.29–0.40 s (index + temp B-tree ORDER BY over
        // ~98k rows) vs All 0.016–0.033 s. After: backwards covering-index scan.
        var path = NewDb();
        try
        {
            var expectedYear = new List<JournalDetail>();
            await using (var store = new JournalStore(path))
            {
                var service = new JournalService(store);
                foreach (var (when, session, item) in new[]
                         {
                             (Now.AddYears(-1), "s1", "OLD_A"),
                             (Now.AddMonths(-1), "s2", "PREV_M"),
                             (Now.AddDays(-2), "s3", "THIS_M_B"),
                             (Now.AddDays(-1), "s4", "THIS_M_A")
                         })
                    await service.AddAsync(Input(when, session, "Alice", item, 10, 0));
                expectedYear = (await store.QueryDetailedAsync(year: 2026))
                    .OrderByDescending(entry => entry.Timestamp).ToList();
            }

            await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT name FROM sqlite_master WHERE type = 'index' AND name IN "
                    + "('ix_journal_year_ts', 'ix_journal_month_ts') ORDER BY name";
                var names = new List<string>();
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) names.Add(reader.GetString(0));
                Assert.Equal(new[] { "ix_journal_month_ts", "ix_journal_year_ts" }, names);
            }
            await using (var plan = connection.CreateCommand())
            {
                plan.CommandText =
                    "EXPLAIN QUERY PLAN SELECT id FROM journal_entries WHERE year = 2026 ORDER BY ts_ms DESC";
                var text = string.Join(" ", PlanRows(plan));
                Assert.Contains("ix_journal_year_ts", text);
                Assert.DoesNotContain("USE TEMP B-TREE FOR ORDER BY", text);
            }
            await using (var plan = connection.CreateCommand())
            {
                plan.CommandText =
                    "EXPLAIN QUERY PLAN SELECT id FROM journal_entries WHERE year = 2026 AND month = 12 ORDER BY ts_ms DESC";
                var text = string.Join(" ", PlanRows(plan));
                Assert.Contains("ix_journal_month_ts", text);
            }

            await using (var store = new JournalStore(path))
            {
                // Reopening leaves the filtered page byte-for-byte identical.
                Assert.Equal(expectedYear, await store.QueryDetailedAsync(year: 2026));
                Assert.Equal(
                    expectedYear.Where(entry => entry.Timestamp.UtcDateTime.Month == 12).ToList(),
                    await store.QueryDetailedAsync(year: 2026, month: 12));
            }
        }
        finally
        {
            CleanupDb(path);
        }
    }

    private static List<string> PlanRows(SqliteCommand command)
    {
        var rows = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) rows.Add(reader.GetString(3));
        return rows;
    }

    // ---- Fix 4: retention prunes by delta, never a full rebuild ----

    [Fact]
    public async Task PruneDeltasBucketsInsteadOfRebuildingEverything()
    {
        // Before: daily prune 12.4–14.6 s holding the journal gate with a full bucket
        // rebuild. After: one upsert per deleted row/basis/period; totals are identical.
        var path = NewDb();
        try
        {
            await using (var store = new JournalStore(path))
            {
                await store.StartSessionAsync("Alice", "old", Now.AddDays(-400));
                await store.CloseSessionAsync("Alice", "old", Now.AddDays(-399));
                await store.StartSessionAsync("Alice", "keep", Now.AddDays(-2));
                await store.CloseSessionAsync("Alice", "keep", Now.AddDays(-1));
                await store.AddAsync(new NewJournalEntry(Now.AddDays(-400), "old", "manual", "T4_CLOTH",
                    ProfitBasis.Realized, 1, 100, 60, ""), "Alice", "old");
                await store.AddAsync(new NewJournalEntry(Now.AddDays(-400), "old", "manual", "T4_WOOD",
                    ProfitBasis.Projected, 1, 10, 0, ""), "Alice", "old");
                await store.AddAsync(new NewJournalEntry(Now.AddDays(-2), "keep", "manual", "T4_BOW",
                    ProfitBasis.Realized, 1, 50, 30, ""), "Alice", "keep");
                await store.AddAsync(new NewJournalEntry(Now.AddDays(-2), "keep", "manual", "T4_BOW",
                    ProfitBasis.Projected, 1, 5, 0, ""), "Alice", "keep");

                // A sentinel bucket survives a delta prune but a full RebuildSql deletes
                // it, so it proves which algorithm ran without relying on timing.
                InsertSentinel(path);

                await store.PruneSessionsWithEntriesAsync(Now.AddDays(-365));

                Assert.Empty(await store.QueryDetailedAsync(session: "old"));
                Assert.Equal(2, (await store.QueryDetailedAsync(session: "keep")).Count);
                Assert.True(SentinelExists(path));

                var afterDelta = await store.GetSummaryAsync(JournalPeriod.All, "all", "Alice");
                Assert.Equal(2, afterDelta.Entries);
                Assert.Equal(20, afterDelta.RealizedProfit);
                Assert.Equal(5, afterDelta.ProjectedProfit);
                Assert.Equal(20, afterDelta.Revenue);
                Assert.Equal(5, afterDelta.Cost);

                var month = await store.GetSummaryAsync(JournalPeriod.Month, "2026-12", "Alice");
                var year = await store.GetSummaryAsync(JournalPeriod.Year, "2026", "Alice");
                Assert.Equal(afterDelta.Entries, month.Entries);
                Assert.Equal(afterDelta.TotalProfit, year.TotalProfit);

                // Delta totals must equal what a full rebuild would have produced.
                await store.RebuildBucketsAsync();
                var afterRebuild = await store.GetSummaryAsync(JournalPeriod.All, "all", "Alice");
                Assert.Equal(afterDelta, afterRebuild);
                Assert.False(SentinelExists(path));
            }
        }
        finally
        {
            CleanupDb(path);
        }
    }

    // ---- Fix 5: post-migration rebuild runs on a worker, gate open to reads ----

    [Fact]
    public async Task MigrationRebuildRunsOnWorkerAndLeavesCorrectTotals()
    {
        var storeSource = Source("Journal", "JournalStore.cs");
        Assert.Contains("Task.Run(() => RebuildBucketsOnWorkerAsync", storeSource);
        Assert.Contains("PRAGMA busy_timeout=5000;", storeSource);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var priorHook = JournalStore.RebuildCommitHook;
        var path = NewDb();
        try
        {
            using (var raw = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(
                        id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER NOT NULL, ts_iso TEXT NOT NULL,
                        session_id TEXT NOT NULL, character_name TEXT NOT NULL DEFAULT '', year INTEGER NOT NULL,
                        month INTEGER NOT NULL, module TEXT NOT NULL, item_id TEXT NOT NULL DEFAULT '',
                        basis TEXT NOT NULL, quantity REAL NOT NULL DEFAULT 0, revenue REAL NOT NULL DEFAULT 0,
                        cost REAL NOT NULL DEFAULT 0, profit REAL NOT NULL, note TEXT NOT NULL DEFAULT '',
                        kind TEXT NOT NULL DEFAULT 'manual', realized_silver REAL NOT NULL DEFAULT 0,
                        projected_silver REAL NOT NULL DEFAULT 0, group_id TEXT NOT NULL DEFAULT '');
                    CREATE TABLE journal_sessions(character_name TEXT NOT NULL, session_id TEXT NOT NULL,
                        started_utc TEXT NOT NULL, closed_utc TEXT, PRIMARY KEY(character_name, session_id));
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month, module,
                        item_id, basis, profit, kind, realized_silver, projected_silver, group_id) VALUES
                        (1735689600000, '2025-01-01T00:00:00Z', 's1', 'Alice', 2025, 1, 'manual', 'A',
                         'Realized', 100, 'manual', 100, 0, 'g1'),
                        (1735776000000, '2025-01-02T00:00:00Z', 's1', 'Alice', 2025, 1, 'manual', 'B',
                         'Realized', 0, 'manual', 0, 50, 'g2'),
                        (1735862400000, '2025-01-03T00:00:00Z', 's1', 'Alice', 2025, 1, 'manual', 'C',
                         'Realized', 25, 'manual', 25, 10, 'g3');
                    """;
                command.ExecuteNonQuery();
            }

            // The constructor itself schedules the worker, so pause it by path before
            // constructing the store. An unrelated store in a parallel test passes through.
            JournalStore.RebuildCommitHook = dbPath =>
            {
                if (!string.Equals(dbPath, path, StringComparison.Ordinal)) return;
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            };
            var store = new JournalStore(path);

            await using (store)
            {
                var rebuild = store.BucketBuildTask;
                Assert.NotNull(rebuild);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(JournalBucketBuildState.Running, store.BucketBuildState);

                // Reads go through the store gate on the main connection; the rebuild
                // is on a separate WAL connection, so this completes while it is paused.
                var during = await store.QueryDetailedAsync(limit: 1).WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Single(during);
                Assert.False(rebuild!.IsCompleted);

                release.TrySetResult();
                await rebuild.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(JournalBucketBuildState.Complete, store.BucketBuildState);

                var all = await store.GetSummaryAsync(JournalPeriod.All, "all");
                Assert.Equal(4, all.Entries);
                Assert.Equal(125, all.RealizedProfit);
                Assert.Equal(60, all.ProjectedProfit);
                Assert.Equal("C", (await store.QueryDetailedAsync(year: 2025))[0].ItemId);
            }
        }
        finally
        {
            // Unblock the worker even if an assertion above failed, so shutdown and
            // file cleanup never hang on the test seam.
            JournalStore.RebuildCommitHook = priorHook;
            release.TrySetResult();
            CleanupDb(path);
        }
    }

    // ---- Fix 6: streamed CSV export, identical bytes and count ----

    [Fact]
    public async Task ExportStreamsRowsAndKeepsExactHeaderEscapingAndCount()
    {
        // Before: 100k-row export 2.1 s, 1.07–1.18 s of it on the UI thread. After:
        // the writer loop runs in Task.Run and consumes StreamDetailedAsync row by row.
        var serviceSource = Source("Journal", "JournalService.cs");
        Assert.Contains("return await Task.Run(async () =>", serviceSource);
        Assert.Contains("_store.StreamDetailedAsync(", serviceSource);

        await using var store = new JournalStore(":memory:");
        var service = new JournalService(store);
        await service.AddAsync(Input(Now, "s1", "Alice", "T4_CLOTH", 10, 0,
            "comma, quote \" and formula =A1\nsecond line", "g,1"));
        await service.AddAsync(Input(Now.AddMinutes(1), "s2", "=BOB", "@SUM", 20, 5, "note", "g\"2"));
        await service.AddAsync(Input(Now.AddYears(-1), "s3", "Carol", "T5_BOW", 30, 0, "old", "old"));

        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-perf-{Guid.NewGuid():N}.csv");
        try
        {
            var filter = new JournalFilter(JournalPeriod.Year, "2026");
            var exported = await service.ExportCsvAsync(path, filter);

            // Recreate the pre-fix algorithm from the buffered query and require an
            // exact byte-for-byte match of the streamed file.
            var entries = await service.QueryAsync(filter);
            var expected = new StringBuilder()
                .AppendLine("group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes");
            foreach (var entry in entries)
                expected.AppendLine(string.Join(",", new[]
                {
                    CsvOut.Quote(entry.GroupId),
                    entry.Timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
                    CsvOut.Quote(entry.CharacterId), CsvOut.Quote(entry.SessionId), CsvOut.Quote(entry.Kind),
                    CsvOut.Quote(entry.ItemId),
                    entry.Quantity.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                    entry.RealizedSilver.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                    entry.ProjectedSilver.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                    CsvOut.Quote(entry.Notes)
                }));

            Assert.Equal(entries.Count, exported);
            Assert.Equal(expected.ToString(), await File.ReadAllTextAsync(path));
            Assert.Contains("\"g,1\"", await File.ReadAllTextAsync(path));
            Assert.Contains("\"g\"\"2\"", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
