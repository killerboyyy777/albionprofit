using AlbionProfit.App;
using AlbionProfit.App.Journal;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Migration/schema-contract regressions for file-backed databases. Both tests open a
/// legacy-shaped on-disk database rather than an in-memory store, because both findings
/// only manifest after a reopen.
/// </summary>
public sealed class MigrationJournalSchemaTests
{
    private static SqliteConnection Raw(string path) => new(
        new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());

    private static int ReadUserVersion(string path)
    {
        using var connection = Raw(path);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    [Fact]
    public async Task BackfillForcesCharacterBucketRebuildOnLegacyDb()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-schema-backfill-{Guid.NewGuid():N}.db");
        try
        {
            // Legacy-shaped but with the modern column set: the character column already
            // exists and the buckets_built marker reads '1', so no column migration or
            // marker change forces a rebuild on its own. Only the backfill changes rows.
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ts_ms INTEGER NOT NULL, ts_iso TEXT NOT NULL, session_id TEXT NOT NULL,
                        character_name TEXT NOT NULL DEFAULT '', year INTEGER NOT NULL, month INTEGER NOT NULL,
                        module TEXT NOT NULL, item_id TEXT NOT NULL DEFAULT '',
                        basis TEXT NOT NULL, quantity REAL NOT NULL DEFAULT 0,
                        revenue REAL NOT NULL DEFAULT 0, cost REAL NOT NULL DEFAULT 0, profit REAL NOT NULL,
                        note TEXT NOT NULL DEFAULT '', kind TEXT NOT NULL DEFAULT 'manual',
                        realized_silver REAL NOT NULL DEFAULT 0, projected_silver REAL NOT NULL DEFAULT 0,
                        group_id TEXT NOT NULL DEFAULT ''
                    );
                    CREATE TABLE journal_sessions (
                        character_name TEXT NOT NULL, session_id TEXT NOT NULL, started_utc TEXT NOT NULL,
                        closed_utc TEXT, PRIMARY KEY (character_name, session_id)
                    );
                    CREATE TABLE journal_period_totals (
                        period TEXT NOT NULL, period_key TEXT NOT NULL, basis TEXT NOT NULL,
                        character_name TEXT NOT NULL DEFAULT '', entries INTEGER NOT NULL,
                        profit REAL NOT NULL, revenue REAL NOT NULL, cost REAL NOT NULL,
                        updated_ts_ms INTEGER NOT NULL,
                        PRIMARY KEY (period, period_key, basis, character_name)
                    );
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                    INSERT INTO journal_sessions VALUES ('Alice', 's1', '2025-01-01T00:00:00Z', NULL);
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month, module,
                        item_id, basis, quantity, revenue, cost, profit, note, kind,
                        realized_silver, projected_silver, group_id)
                    VALUES (1735689600000, '2025-01-01T00:00:00Z', 's1', '', 2025, 1, 'manual',
                        'T4_CLOTH', 'Realized', 1, 100, 0, 100, '', 'manual', 100, 0, 'g1');
                    -- Bucket written while the character was still empty: combined totals
                    -- show it, the character-scoped summary does not (until the rebuild).
                    INSERT INTO journal_period_totals(period, period_key, basis, character_name, entries,
                        profit, revenue, cost, updated_ts_ms)
                    VALUES ('all', 'all', 'Realized', '', 1, 100, 100, 0, 1735689600000);
                    """;
                command.ExecuteNonQuery();
            }

            await using (var store = new JournalStore(path))
            {
                var detail = Assert.Single(await store.QueryDetailedAsync(character: "Alice", session: "s1"));
                Assert.Equal("Alice", detail.CharacterId); // backfilled from the session on open

                var all = await store.GetSummaryAsync(JournalPeriod.All, "all");
                Assert.Equal(1, all.Entries);
                Assert.Equal(100, all.RealizedProfit, 3);

                // Before the fix this stayed 0/0: the backfill updated journal_entries but
                // left the aggregated bucket under '' because no rebuild was triggered.
                var alice = await store.GetSummaryAsync(JournalPeriod.All, "all", "Alice");
                Assert.Equal(1, alice.Entries);
                Assert.Equal(100, alice.RealizedProfit, 3);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly after checkpoint */ }
        }
    }

    [Fact]
    public async Task LegacyDatabaseIsStampedAndDowngradeIsRejected()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-schema-version-{Guid.NewGuid():N}.db");
        try
        {
            // A brand-new file has user_version 0: indistinguishable from a legacy store.
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = "CREATE TABLE legacy(x INTEGER);";
                command.ExecuteNonQuery();
            }
            Assert.Equal(0, ReadUserVersion(path));

            await using (var db = new SqliteDatabase(path, SqlitePragmaMode.None))
            {
                Assert.NotNull(db.Connection);
            }
            Assert.Equal(SqliteDatabase.CurrentSchemaVersion, ReadUserVersion(path));

            // Reopening is idempotent: an already-stamped version is left alone.
            await using (var db = new SqliteDatabase(path, SqlitePragmaMode.None))
            {
                Assert.NotNull(db.Connection);
            }
            Assert.Equal(SqliteDatabase.CurrentSchemaVersion, ReadUserVersion(path));

            // Simulate a file written by a newer build; an older build must refuse the
            // write path rather than fail later with an ON CONFLICT mismatch.
            var tooNew = SqliteDatabase.CurrentSchemaVersion + 1;
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = $"PRAGMA user_version = {tooNew};";
                command.ExecuteNonQuery();
            }
            Assert.Equal(tooNew, ReadUserVersion(path));

            var exception = Assert.Throws<InvalidOperationException>(
                () => new SqliteDatabase(path, SqlitePragmaMode.None));
            Assert.Contains(path, exception.Message);
            Assert.Contains("schema version", exception.Message);
            Assert.Contains(tooNew.ToString(), exception.Message);
            Assert.Contains(SqliteDatabase.CurrentSchemaVersion.ToString(), exception.Message);

            // The rejected open left the marker untouched.
            Assert.Equal(tooNew, ReadUserVersion(path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly after checkpoint */ }
        }
    }
}
