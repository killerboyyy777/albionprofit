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

    // A database already migrated by an older build: every modern column is present and
    // buckets_built reads '1', but the silver legs are all 0 while profit still holds the
    // money. This is the shape the old addedSilver-guarded backfill never healed.
    private const string ModernEntries =
        """
        CREATE TABLE journal_entries (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            ts_ms INTEGER NOT NULL, ts_iso TEXT NOT NULL, session_id TEXT NOT NULL,
            character_name TEXT NOT NULL DEFAULT '', year INTEGER NOT NULL, month INTEGER NOT NULL,
            module TEXT NOT NULL, item_id TEXT NOT NULL DEFAULT '',
            basis TEXT NOT NULL CHECK (basis IN ('Realized', 'Projected')),
            quantity REAL NOT NULL DEFAULT 0, revenue REAL NOT NULL DEFAULT 0,
            cost REAL NOT NULL DEFAULT 0, profit REAL NOT NULL,
            note TEXT NOT NULL DEFAULT '', kind TEXT NOT NULL DEFAULT 'manual',
            realized_silver REAL NOT NULL DEFAULT 0, projected_silver REAL NOT NULL DEFAULT 0,
            group_id TEXT NOT NULL DEFAULT ''
        );
        """;

    // Half-migrated: realized_silver is present with real values, but a crash before the
    // projected_silver ALTER left that column missing. The old single UPDATE keyed to the
    // combined addedSilver flag rewrote BOTH legs and zeroed the real realized values.
    private const string HalfMigratedEntries =
        """
        CREATE TABLE journal_entries (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            ts_ms INTEGER NOT NULL, ts_iso TEXT NOT NULL, session_id TEXT NOT NULL,
            character_name TEXT NOT NULL DEFAULT '', year INTEGER NOT NULL, month INTEGER NOT NULL,
            module TEXT NOT NULL, item_id TEXT NOT NULL DEFAULT '',
            basis TEXT NOT NULL CHECK (basis IN ('Realized', 'Projected')),
            quantity REAL NOT NULL DEFAULT 0, revenue REAL NOT NULL DEFAULT 0,
            cost REAL NOT NULL DEFAULT 0, profit REAL NOT NULL,
            note TEXT NOT NULL DEFAULT '', kind TEXT NOT NULL DEFAULT 'manual',
            realized_silver REAL NOT NULL DEFAULT 0,
            group_id TEXT NOT NULL DEFAULT ''
        );
        """;

    // Supporting tables for a build that has already stamped buckets_built = '1'. The
    // marker and the fully-formed period buckets mean no repair other than the silver
    // healing can force a rebuild on open.
    private const string ModernSupportingTables =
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
        INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
        INSERT INTO journal_sessions VALUES ('Alice', 's1', '2025-01-01T00:00:00Z', NULL);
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

    // Finding 1: a database migrated by an older build has the columns and buckets_built='1'
    // but all-zero silver. The old backfill was gated on the columns being added on THIS
    // open, so it never ran and changed stayed false: no rebuild, no money in the summary.
    [Fact]
    public async Task AlreadyMigratedAllZeroSilverIsHealedAndReopenKeepsEdits()
    {
        var path = NewPath("already-migrated");
        try
        {
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = ModernEntries + "\n" + ModernSupportingTables + """
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                        module, item_id, basis, quantity, revenue, cost, profit, note, kind,
                        realized_silver, projected_silver, group_id)
                    VALUES (1735689600000, '2025-01-01T00:00:00Z', 's1', 'Alice', 2025, 1, 'trade', 'T4_CLOTH',
                            'Realized', 1, 100, 0, 100, 'sold', 'manual', 0, 0, 'g1'),
                           (1735776000000, '2025-01-02T00:00:00Z', 's1', 'Alice', 2025, 1, 'craft', 'T5_BOW',
                            'Projected', 2, 50, 0, 50, 'planned', 'manual', 0, 0, 'g2');
                    """;
                command.ExecuteNonQuery();
            }

            await using (var store = new JournalStore(path))
            {
                await SettleJournalAsync(store);

                var summary = await store.GetSummaryAsync(JournalPeriod.All, "all");
                Assert.Equal(2, summary.Entries);
                Assert.Equal(100, summary.RealizedProfit, 3);
                Assert.Equal(50, summary.ProjectedProfit, 3);

                var detail = await store.QueryDetailedAsync();
                Assert.Contains(detail, row => row.RealizedSilver == 100 && row.ProjectedSilver == 0);
                Assert.Contains(detail, row => row.ProjectedSilver == 50 && row.RealizedSilver == 0);

                using var check = Raw(path);
                check.Open();
                using var command = check.CreateCommand();
                command.CommandText = """
                    SELECT COALESCE(SUM(realized_silver), 0), COALESCE(SUM(projected_silver), 0),
                           COALESCE(SUM(profit), 0) FROM journal_entries;
                    """;
                using (var reader = command.ExecuteReader())
                {
                    Assert.True(reader.Read());
                    Assert.Equal(100d, reader.GetDouble(0), 3);
                    Assert.Equal(50d, reader.GetDouble(1), 3);
                    Assert.Equal(150d, reader.GetDouble(2), 3); // profit itself is untouched
                }

                // A user edit after the heal must survive the next open: the predicate
                // no longer matches once the legs hold a non-zero value.
                using var edit = check.CreateCommand();
                edit.CommandText = """
                    UPDATE journal_entries SET realized_silver = 777 WHERE basis = 'Realized';
                    UPDATE journal_entries SET projected_silver = 999 WHERE basis = 'Projected';
                    """;
                edit.ExecuteNonQuery();
            }

            await using (var reopened = new JournalStore(path))
            {
                await SettleJournalAsync(reopened);
                using var check = Raw(path);
                check.Open();
                using var command = check.CreateCommand();
                command.CommandText = """
                    SELECT COALESCE(SUM(realized_silver), 0), COALESCE(SUM(projected_silver), 0) FROM journal_entries;
                    """;
                using var reader = command.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal(777d, reader.GetDouble(0), 3);
                Assert.Equal(999d, reader.GetDouble(1), 3);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly after checkpoint */ }
        }
    }

    // The heal is a one-time repair recorded in journal_meta. A direct-SQL edit that sets
    // a healed leg back to 0 on a row with non-zero profit must NOT be healed again on the
    // next open: only the legacy all-zero shape is eligible, and the durable marker makes
    // that decision without relying on this open's column ALTERs.
    [Fact]
    public async Task SilverHealedMarkerPreventsReHealingADirectSqlZero()
    {
        var path = NewPath("silver-healed-marker");
        try
        {
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = ModernEntries + "\n" + ModernSupportingTables + """
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                        module, item_id, basis, quantity, revenue, cost, profit, note, kind,
                        realized_silver, projected_silver, group_id)
                    VALUES (1735689600000, '2025-01-01T00:00:00Z', 's1', 'Alice', 2025, 1, 'trade', 'T4_CLOTH',
                            'Realized', 1, 100, 0, 100, 'sold', 'manual', 0, 0, 'g1');
                    """;
                command.ExecuteNonQuery();
            }

            await using (var first = new JournalStore(path))
            {
                await SettleJournalAsync(first);
                using var check = Raw(path);
                check.Open();
                using var command = check.CreateCommand();
                command.CommandText = "SELECT realized_silver FROM journal_entries WHERE basis = 'Realized'";
                Assert.Equal(100d, Convert.ToDouble(command.ExecuteScalar()), 3);
                command.CommandText = "SELECT value FROM journal_meta WHERE name = 'silver_healed'";
                Assert.Equal("1", command.ExecuteScalar() as string);

                // Direct SQL sets the leg to 0 while profit still carries money.
                using var edit = check.CreateCommand();
                edit.CommandText = "UPDATE journal_entries SET realized_silver = 0 WHERE basis = 'Realized'";
                edit.ExecuteNonQuery();
            }

            await using (var reopened = new JournalStore(path))
            {
                await SettleJournalAsync(reopened);
                using var check = Raw(path);
                check.Open();
                using var command = check.CreateCommand();
                command.CommandText = "SELECT realized_silver FROM journal_entries WHERE basis = 'Realized'";
                Assert.Equal(0d, Convert.ToDouble(command.ExecuteScalar()), 3);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly after checkpoint */ }
        }
    }

    // Finding 2: a crash left only projected_silver to be added. The single old UPDATE
    // keyed to the combined addedSilver flag rewrote BOTH legs for every row, zeroing the
    // real realized value (60). Each leg must be backfilled on its own state only.
    [Fact]
    public async Task HalfMigratedDbKeepsRealizedValuesWhileBackfillingProjected()
    {
        var path = NewPath("half-migrated");
        try
        {
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = HalfMigratedEntries + "\n" + ModernSupportingTables + """
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                        module, item_id, basis, quantity, revenue, cost, profit, note, kind,
                        realized_silver, group_id)
                    VALUES (1735689600000, '2025-01-01T00:00:00Z', 's1', 'Alice', 2025, 1, 'trade', 'T4_CLOTH',
                            'Realized', 1, 100, 0, 100, 'real', 'manual', 60, 'g1'),
                           (1735776000000, '2025-01-02T00:00:00Z', 's1', 'Alice', 2025, 1, 'trade', 'T5_BOW',
                            'Projected', 2, 50, 0, 50, 'planned', 'manual', 0, 'g2');
                    """;
                command.ExecuteNonQuery();
            }

            await using (var store = new JournalStore(path))
            {
                await SettleJournalAsync(store);

                var detail = await store.QueryDetailedAsync();
                var real = Assert.Single(detail, row => row.Notes == "real");
                Assert.Equal(60, real.RealizedSilver, 3); // NOT overwritten with profit (100)
                Assert.Equal(0, real.ProjectedSilver, 3);
                var planned = Assert.Single(detail, row => row.Notes == "planned");
                Assert.Equal(50, planned.ProjectedSilver, 3);
                Assert.Equal(0, planned.RealizedSilver, 3);

                var summary = await store.GetSummaryAsync(JournalPeriod.All, "all");
                Assert.Equal(60, summary.RealizedProfit, 3);
                Assert.Equal(50, summary.ProjectedProfit, 3);

                using var check = Raw(path);
                check.Open();
                using var command = check.CreateCommand();
                command.CommandText =
                    "SELECT COUNT(*) FROM pragma_table_info('journal_entries') WHERE name = 'projected_silver'";
                Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar()));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly after checkpoint */ }
        }
    }

    // The same half-migrated shape, but a BEFORE UPDATE trigger aborts the backfill. The
    // ALTER (adding projected_silver) and the backfill share one transaction, so a failure
    // must roll both back: the column stays absent and the real realized value survives.
    [Fact]
    public void FailedHalfMigrationRollsBackColumnAndBackfill()
    {
        var path = NewPath("migration-rollback");
        try
        {
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = HalfMigratedEntries + "\n" + ModernSupportingTables + """
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month,
                        module, item_id, basis, quantity, revenue, cost, profit, note, kind,
                        realized_silver, group_id)
                    VALUES (1735689600000, '2025-01-01T00:00:00Z', 's1', 'Alice', 2025, 1, 'trade', 'T4_CLOTH',
                            'Realized', 1, 100, 0, 100, 'real', 'manual', 60, 'g1'),
                           (1735776000000, '2025-01-02T00:00:00Z', 's1', 'Alice', 2025, 1, 'trade', 'T5_BOW',
                            'Projected', 2, 50, 0, 50, 'planned', 'manual', 0, 'g2');
                    CREATE TRIGGER abort_migration BEFORE UPDATE ON journal_entries
                    BEGIN SELECT RAISE(ABORT, 'forced migration failure'); END;
                    """;
                command.ExecuteNonQuery();
            }

            Assert.NotNull(Record.Exception(() => new JournalStore(path)));

            using var check = Raw(path);
            check.Open();
            using var checkCommand = check.CreateCommand();
            checkCommand.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('journal_entries') WHERE name = 'projected_silver'";
            Assert.Equal(0L, Convert.ToInt64(checkCommand.ExecuteScalar())); // ALTER rolled back
            checkCommand.CommandText = "SELECT realized_silver FROM journal_entries WHERE note = 'real'";
            Assert.Equal(60d, Convert.ToDouble(checkCommand.ExecuteScalar()), 3);
            checkCommand.CommandText = "SELECT COUNT(*) FROM journal_entries WHERE realized_silver = 0 AND profit = 100";
            Assert.Equal(0L, Convert.ToInt64(checkCommand.ExecuteScalar())); // no partial backfill
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* leaked handle from the failed open may linger */ }
        }
    }
}
