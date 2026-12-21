using AlbionProfit.App.Journal;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Upgrade matrix for journal.db files written by historical builds. Both findings are
/// reproduced from on-disk DDL: a migration defect only shows up when an old file is
/// opened, never on a fresh in-memory store.
/// </summary>
public sealed class UpgradeMatrixJournalTests
{
    private static SqliteConnection Raw(string path) => new(
        new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());

    private static string NewPath(string tag) =>
        Path.Combine(Path.GetTempPath(), $"albionprofit-upgrade-{tag}-{Guid.NewGuid():N}.db");

    private static async Task SettleJournalAsync(JournalStore store)
    {
        var rebuild = store.BucketBuildTask;
        if (rebuild is not null) await rebuild;
    }

    // Historical shapes. Money lives only in profit, basis selects the leg, and neither
    // a character column nor the silver columns exist yet: the migration adds the latter
    // with DEFAULT 0, which is exactly where the money used to disappear.
    private const string EarliestEntries =
        """
        CREATE TABLE journal_entries (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            ts_ms INTEGER NOT NULL, ts_iso TEXT NOT NULL, session_id TEXT NOT NULL,
            year INTEGER NOT NULL, month INTEGER NOT NULL,
            module TEXT NOT NULL, item_id TEXT NOT NULL DEFAULT '',
            basis TEXT NOT NULL, quantity REAL NOT NULL DEFAULT 0,
            revenue REAL NOT NULL DEFAULT 0, cost REAL NOT NULL DEFAULT 0,
            profit REAL NOT NULL, note TEXT NOT NULL DEFAULT ''
        );
        """;

    private const string PreCharacterEntries =
        """
        CREATE TABLE journal_entries (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            ts_ms INTEGER NOT NULL, ts_iso TEXT NOT NULL, session_id TEXT NOT NULL,
            year INTEGER NOT NULL, month INTEGER NOT NULL,
            module TEXT NOT NULL, item_id TEXT NOT NULL DEFAULT '',
            basis TEXT NOT NULL, quantity REAL NOT NULL DEFAULT 0,
            revenue REAL NOT NULL DEFAULT 0, cost REAL NOT NULL DEFAULT 0,
            profit REAL NOT NULL, note TEXT NOT NULL DEFAULT '',
            kind TEXT NOT NULL DEFAULT 'manual', group_id TEXT NOT NULL DEFAULT ''
        );
        """;

    // Shared historical tables and the two rows from the finding: a Realized 100 and a
    // Projected 50. The inserts only use columns common to both entry shapes above.
    private const string LegacyFixture =
        """
        CREATE TABLE journal_sessions (
            character_name TEXT NOT NULL, session_id TEXT NOT NULL, started_utc TEXT NOT NULL,
            closed_utc TEXT, PRIMARY KEY (character_name, session_id));
        CREATE TABLE journal_period_totals (
            period TEXT NOT NULL, period_key TEXT NOT NULL, basis TEXT NOT NULL,
            character_name TEXT NOT NULL DEFAULT '', entries INTEGER NOT NULL,
            profit REAL NOT NULL, revenue REAL NOT NULL, cost REAL NOT NULL,
            updated_ts_ms INTEGER NOT NULL,
            PRIMARY KEY (period, period_key, basis, character_name));
        CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
        INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '0');
        INSERT INTO journal_sessions VALUES ('Alice', 's1', '2025-01-01T00:00:00Z', NULL);
        INSERT INTO journal_entries(ts_ms, ts_iso, session_id, year, month, module, item_id,
            basis, quantity, revenue, cost, profit, note)
        VALUES (1735689600000, '2025-01-01T00:00:00Z', 's1', 2025, 1, 'trade', 'T4_CLOTH',
                'Realized', 1, 100, 0, 100, 'sold'),
               (1735776000000, '2025-01-02T00:00:00Z', 's1', 2025, 1, 'craft', 'T5_BOW',
                'Projected', 2, 50, 0, 50, 'planned');
        """;

    public static IEnumerable<object[]> LegacyShapes()
    {
        yield return new object[] { "earliest", EarliestEntries };
        yield return new object[] { "pre-character", PreCharacterEntries };
    }

    // Finding 1: without the backfill the migrated rows have 0/0 silver but profit 150,
    // and the all-time summary reads entries=0/realized=0 because the rebuild aggregates
    // the silver columns. The split mirrors JournalStore.AddAsync (basis -> one leg).
    [Theory]
    [MemberData(nameof(LegacyShapes))]
    public async Task LegacySilverBackfillRestoresMoneyAndSurvivesReopen(string tag, string entriesDdl)
    {
        var path = NewPath(tag);
        try
        {
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = entriesDdl + "\n" + LegacyFixture;
                command.ExecuteNonQuery();
            }

            await using (var store = new JournalStore(path))
            {
                await SettleJournalAsync(store);

                var detail = await store.QueryDetailedAsync();
                Assert.Equal(2, detail.Count);
                Assert.Equal(2, detail.Count(row => row.CharacterId == "Alice"));
                Assert.Contains(detail, row => row.RealizedSilver == 100 && row.ProjectedSilver == 0);
                Assert.Contains(detail, row => row.ProjectedSilver == 50 && row.RealizedSilver == 0);

                var summary = await store.GetSummaryAsync(JournalPeriod.All, "all");
                Assert.Equal(2, summary.Entries);
                Assert.Equal(100, summary.RealizedProfit, 3);
                Assert.Equal(50, summary.ProjectedProfit, 3);

                // Profit itself is untouched; the money moved into the correct legs.
                using (var check = Raw(path))
                {
                    check.Open();
                    using var command = check.CreateCommand();
                    command.CommandText = """
                        SELECT COUNT(*), COALESCE(SUM(realized_silver), 0),
                               COALESCE(SUM(projected_silver), 0), COALESCE(SUM(profit), 0)
                        FROM journal_entries;
                        """;
                    using var reader = command.ExecuteReader();
                    Assert.True(reader.Read());
                    Assert.Equal(2L, reader.GetInt64(0));
                    Assert.Equal(100d, reader.GetDouble(1), 3);
                    Assert.Equal(50d, reader.GetDouble(2), 3);
                    Assert.Equal(150d, reader.GetDouble(3), 3);

                    // A user edit after migration must survive the next open: the
                    // backfill is guarded on the columns being newly added.
                    using var edit = check.CreateCommand();
                    edit.CommandText = "UPDATE journal_entries SET realized_silver = 777 WHERE basis = 'Realized'";
                    edit.ExecuteNonQuery();
                }
            }

            await using (var reopened = new JournalStore(path))
            {
                await SettleJournalAsync(reopened);
                using var check = Raw(path);
                check.Open();
                using var command = check.CreateCommand();
                command.CommandText = "SELECT realized_silver FROM journal_entries WHERE basis = 'Realized'";
                Assert.Equal(777d, Convert.ToDouble(command.ExecuteScalar()), 3);
                Assert.Equal(2, (await reopened.QueryDetailedAsync()).Count);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly after checkpoint */ }
        }
    }

    // Finding 2: a legacy row can carry NULL numeric values even when the silver columns
    // already exist. Before the fix QueryDetailedAsync threw "The data is NULL at
    // ordinal 8"; the migration now COALESCEs them and the detail reads are NULL-safe.
    [Fact]
    public async Task LegacyNullNumericValuesReadAsZeroAndSurviveReopen()
    {
        var path = NewPath("null-numeric");
        try
        {
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER,
                        ts_iso TEXT, session_id TEXT, character_name TEXT, year INTEGER, month INTEGER,
                        module TEXT, item_id TEXT, basis TEXT, quantity REAL, revenue REAL, cost REAL,
                        profit REAL, note TEXT, kind TEXT, group_id TEXT,
                        realized_silver REAL, projected_silver REAL);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT,
                        character_name TEXT, entries INTEGER, profit REAL, revenue REAL, cost REAL,
                        updated_ts_ms INTEGER, PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT,
                        closed_utc TEXT, PRIMARY KEY(character_name, session_id));
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '0');
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                        module, item_id, basis, quantity, revenue, cost, profit, note, kind, group_id,
                        realized_silver, projected_silver) VALUES
                        (1735689600000, '2025-01-01T00:00:00Z', 's1', 'Alice', 2025, 1, 'trade',
                         'T4_CLOTH', 'Realized', NULL, NULL, NULL, NULL, 'null legacy', 'manual',
                         'g1', NULL, NULL),
                        (1735776000000, '2025-01-02T00:00:00Z', 's1', 'Alice', 2025, 1, 'trade',
                         'T5_BOW', 'Realized', 2, 100, 40, 60, 'normal', 'manual', 'g2', 60, 0);
                    """;
                command.ExecuteNonQuery();
            }

            await using (var store = new JournalStore(path))
            {
                await SettleJournalAsync(store);

                var rows = await store.QueryDetailedAsync();
                Assert.Equal(2, rows.Count);
                var legacy = Assert.Single(rows, row => row.Notes == "null legacy");
                Assert.Equal(0, legacy.Quantity, 3);
                Assert.Equal(0, legacy.RealizedSilver, 3);
                Assert.Equal(0, legacy.ProjectedSilver, 3);

                using var check = Raw(path);
                check.Open();
                using var command = check.CreateCommand();
                command.CommandText = """
                    SELECT COUNT(*) FROM journal_entries
                    WHERE quantity IS NULL OR profit IS NULL
                       OR realized_silver IS NULL OR projected_silver IS NULL;
                    """;
                Assert.Equal(0L, Convert.ToInt64(command.ExecuteScalar()));
            }

            // Reopen is idempotent: the normalized zeros persist and the grid still reads.
            await using (var reopened = new JournalStore(path))
            {
                await SettleJournalAsync(reopened);
                Assert.Equal(2, (await reopened.QueryDetailedAsync()).Count);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly after checkpoint */ }
        }
    }
}
