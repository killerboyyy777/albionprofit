using System.Globalization;
using AlbionProfit.App.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Regression coverage for the pre-server market_normals schema: opening a legacy market.db must
/// carry its cleaned prices into the server-scoped table rather than dropping them, and reopening
/// the same database must be a no-op.
/// </summary>
public sealed class MigrationMarketNormalsTests
{
    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string NewDbPath() =>
        Path.Combine(Path.GetTempPath(), $"albionprofit-normals-legacy-{Guid.NewGuid():N}.db");

    private static void CreateLegacyTable(string path, string schema, string rows)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TABLE market_normals ({schema}); {rows}";
        command.ExecuteNonQuery();
    }

    private static long CountRows(string path)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM market_normals";
        return (long)command.ExecuteScalar()!;
    }

    private static void Cleanup(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(path + suffix); }
            catch (IOException) { /* handle may linger briefly after a checkpoint */ }
        }
    }

    [Fact]
    public async Task LegacyNormalsSurviveServerScopedMigrationAndReopenIsIdempotent()
    {
        // Realistic legacy shape: every column except the newly added `server`.
        var path = NewDbPath();
        var firstAt = "2026-12-20T10:00:00.0000000+00:00";
        var secondAt = "2026-12-20T11:00:00.0000000+00:00";
        try
        {
            CreateLegacyTable(path,
                "item_id TEXT NOT NULL, quality INTEGER NOT NULL, normal INTEGER NOT NULL, " +
                "volume_7d REAL NOT NULL DEFAULT 0, computed_utc TEXT NOT NULL, " +
                "PRIMARY KEY (item_id, quality)",
                "INSERT INTO market_normals(item_id, quality, normal, volume_7d, computed_utc) VALUES " +
                $"('T4_BOW', 1, 1234, 12.5, '{firstAt}'), " +
                $"('T5_CLOTH', 2, 5678, 3.25, '{secondAt}');");

            await using (var store = new MarketStore(path))
            {
                var normals = await store.GetNormalsAsync("europe");
                Assert.Equal(2, normals.Count);

                var bow = normals[MarketQuote.KeyFor("T4_BOW", "", 1)];
                Assert.Equal("europe", bow.Server);
                Assert.Equal("T4_BOW", bow.ItemId);
                Assert.Equal(1, bow.Quality);
                Assert.Equal(1234L, bow.Normal);
                Assert.Equal(12.5, bow.Volume7d);
                Assert.Equal(Parse(firstAt), bow.ComputedUtc);

                var cloth = normals[MarketQuote.KeyFor("T5_CLOTH", "", 2)];
                Assert.Equal("europe", cloth.Server);
                Assert.Equal(5678L, cloth.Normal);
                Assert.Equal(3.25, cloth.Volume7d);
                Assert.Equal(Parse(secondAt), cloth.ComputedUtc);
            }

            Assert.Equal(2L, CountRows(path));

            // A second open sees the new-shaped table, skips the migration, and neither
            // duplicates rows nor throws.
            await using (var reopened = new MarketStore(path))
            {
                var again = await reopened.GetNormalsAsync("europe");
                Assert.Equal(2, again.Count);
                Assert.Equal(1234L, again[MarketQuote.KeyFor("T4_BOW", "", 1)].Normal);
            }
            Assert.Equal(2L, CountRows(path));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task LegacyNormalsWithoutVolumeOrComputedUseSafeDefaults()
    {
        // Older legacy shape: only the three core columns, no server/volume/computed.
        var path = NewDbPath();
        try
        {
            CreateLegacyTable(path,
                "item_id TEXT NOT NULL, quality INTEGER NOT NULL, normal INTEGER NOT NULL, " +
                "PRIMARY KEY (item_id, quality)",
                "INSERT INTO market_normals(item_id, quality, normal) VALUES " +
                "('T4_SWORD', 1, 100), ('T6_HELM', 3, 999);");

            await using var store = new MarketStore(path);
            var normals = await store.GetNormalsAsync("europe");

            Assert.Equal(2, normals.Count);
            var sword = normals[MarketQuote.KeyFor("T4_SWORD", "", 1)];
            Assert.Equal("europe", sword.Server);
            Assert.Equal(100L, sword.Normal);
            Assert.Equal(0, sword.Volume7d);
            Assert.Equal(DateTimeOffset.UnixEpoch, sword.ComputedUtc);

            var helm = normals[MarketQuote.KeyFor("T6_HELM", "", 3)];
            Assert.Equal("europe", helm.Server);
            Assert.Equal(999L, helm.Normal);
            Assert.Equal(0, helm.Volume7d);
            Assert.Equal(DateTimeOffset.UnixEpoch, helm.ComputedUtc);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task LegacyDuplicateKeysAreMigratedWithoutError()
    {
        // A legacy table with no primary key can hold duplicate (item_id, quality) rows;
        // the server-scoped PK must absorb them via OR REPLACE rather than abort.
        var path = NewDbPath();
        try
        {
            CreateLegacyTable(path,
                "item_id TEXT, quality INTEGER, normal INTEGER",
                "INSERT INTO market_normals(item_id, quality, normal) VALUES " +
                "('T4_BOW', 1, 100), ('T4_BOW', 1, 200), ('T5_CLOTH', 2, 300);");

            await using var store = new MarketStore(path);
            var normals = await store.GetNormalsAsync("europe");

            Assert.Equal(2, normals.Count);
            Assert.Equal(200L, normals[MarketQuote.KeyFor("T4_BOW", "", 1)].Normal);
            Assert.Equal(300L, normals[MarketQuote.KeyFor("T5_CLOTH", "", 2)].Normal);
        }
        finally
        {
            Cleanup(path);
        }
    }
}
