using AlbionProfit.App.Journal;

using Microsoft.Data.Sqlite;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 5: backfill_scanned=1 used to be permanent, so an empty-character entry that
/// became resolvable after a session row was imported was never backfilled. Clearing the
/// marker on every session insert makes the next open re-run the cheap, index-backed probe
/// and re-offload the backfill to a worker. The CSV import path restores sessions through
/// this same JournalStore.StartSessionAsync, so it is covered by the same reset.
/// </summary>
/// <remarks>
/// Joins the SweepScaleIndexes collection: the constructor-side probe and the backfill
/// worker use static seams shared with those tests.
/// </remarks>
[Collection("SweepScaleIndexes")]
public sealed class ConfirmBackfillMarkerTests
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

    private static string NewDb() =>
        Path.Combine(Path.GetTempPath(), $"albionprofit-confirm-backfill-marker-{Guid.NewGuid():N}.db");

    private static void CleanupDb(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(path + suffix); }
            catch (IOException) { /* WAL handle may linger briefly */ }
    }

    /// <summary>
    /// A modern-shape, file-backed journal with buckets_built='1' and one empty-character
    /// entry whose session ('late-session') has no row yet. The first open therefore probes
    /// once, finds nothing resolvable and marks the pass complete.
    /// </summary>
    private static void CreateDb(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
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
            CREATE TABLE journal_period_totals (
                period TEXT NOT NULL, period_key TEXT NOT NULL, basis TEXT NOT NULL,
                character_name TEXT NOT NULL DEFAULT '', entries INTEGER NOT NULL, profit REAL NOT NULL,
                revenue REAL NOT NULL, cost REAL NOT NULL, updated_ts_ms INTEGER NOT NULL,
                PRIMARY KEY(period, period_key, basis, character_name)
            );
            CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');

            -- No matching journal_sessions row yet: unresolvable on the first open.
            INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                module, item_id, basis, profit, realized_silver, group_id)
            VALUES (1735689600000, '2025-01-01T00:00:00Z', 'late-session', '', 2025, 1,
                'manual', 'T4_CLOTH', 'Realized', 100, 100, 'g1');
            """;
        command.ExecuteNonQuery();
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

    private static string ReadCharacter(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT character_name FROM journal_entries WHERE session_id = 'late-session'";
        return (string)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task SessionInsertClearsMarkerAndLateResolvableEntryIsBackfilled()
    {
        // Guard the source-level contract: the reset lives in the session-insert path and
        // never touches the one-time silver_healed repair marker.
        var source = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "AlbionProfit.App", "Journal", "JournalStore.cs"));
        var start = source.IndexOf("public async Task StartSessionAsync", StringComparison.Ordinal);
        var end = source.IndexOf("public Task CloseSessionAsync", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var method = source[start..end];
        Assert.Contains("INSERT OR IGNORE INTO journal_meta(name, value) VALUES ('backfill_scanned', '0');", method);
        Assert.Contains("UPDATE journal_meta SET value = '0' WHERE name = 'backfill_scanned';", method);
        Assert.DoesNotContain("silver_healed", method);

        var path = NewDb();
        try
        {
            CreateDb(path);

            // Step 1: first open examines the empty row, finds no matching session and
            // records the completed pass. No worker is scheduled and the row stays empty.
            await using (var first = new JournalStore(path))
                Assert.Null(first.BackfillTask);
            Assert.Equal("1", ReadMeta(path, "backfill_scanned"));
            Assert.Equal("", ReadCharacter(path));

            // Step 2: importing/starting the matching session clears the marker. Nothing is
            // backfilled until the journal is reopened.
            await using (var writer = new JournalStore(path))
                await writer.StartSessionAsync("Alice", "late-session",
                    new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
            Assert.Equal("0", ReadMeta(path, "backfill_scanned"));
            Assert.Equal("", ReadCharacter(path));

            // Step 3: reopen re-probes, sees the now-resolvable row and offloads the backfill
            // to a worker, which resolves the owner and cycles the marker back to 1.
            await using (var second = new JournalStore(path))
            {
                var backfill = second.BackfillTask;
                Assert.NotNull(backfill);
                await backfill!.WaitAsync(TimeSpan.FromSeconds(10));
                var rebuild = second.BucketBuildTask;
                if (rebuild is not null) await rebuild.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.Equal("Alice", ReadCharacter(path));
            Assert.Equal("1", ReadMeta(path, "backfill_scanned"));
        }
        finally
        {
            CleanupDb(path);
        }
    }
}
