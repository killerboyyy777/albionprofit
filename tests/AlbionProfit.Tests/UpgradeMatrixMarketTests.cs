using System.Globalization;
using AlbionProfit.App.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Regression coverage for the market.db upgrade matrix built from historical DDL shapes. In
/// particular a half-migrated market_normals table (the `server` column was added, but a later
/// partial upgrade never added volume_7d/computed_utc) must still be rebuilt: GetNormalsAsync
/// selects all six columns, so leaving that shape untouched throws "no such column: volume_7d".
/// A fully migrated table must be left alone, and a second open must be idempotent.
/// </summary>
public sealed class UpgradeMatrixMarketTests
{
    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string NewDbPath() =>
        Path.Combine(Path.GetTempPath(), $"albionprofit-upgrade-market-{Guid.NewGuid():N}.db");

    private static SqliteConnection Open(string path) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());

    private static void CreateLegacyTable(string path, string schema, string rows)
    {
        using var connection = Open(path);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TABLE market_normals ({schema}); {rows}";
        command.ExecuteNonQuery();
    }

    private static long CountRows(string path)
    {
        using var connection = Open(path);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM market_normals";
        return (long)command.ExecuteScalar()!;
    }

    private static bool HasColumn(string path, string column)
    {
        using var connection = Open(path);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(market_normals)";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (string.Equals(reader.GetString(1), column, StringComparison.Ordinal)) return true;
        return false;
    }

    private static void AddSentinel(string path)
    {
        using var connection = Open(path);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "ALTER TABLE market_normals ADD COLUMN sentinel TEXT NOT NULL DEFAULT 'keep'";
        command.ExecuteNonQuery();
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
    public async Task HalfMigratedNormalsWithServerButNoVolumeOrComputedAreRebuiltWithDefaults()
    {
        // Historical half-migrated shape: `server` is present, but the later volume_7d and
        // computed_utc columns never landed. The server-only gate used to skip this table and
        // GetNormalsAsync then threw "no such column: volume_7d".
        var path = NewDbPath();
        try
        {
            CreateLegacyTable(path,
                "server TEXT NOT NULL DEFAULT 'europe', " +
                "item_id TEXT NOT NULL, quality INTEGER NOT NULL, normal INTEGER NOT NULL, " +
                "PRIMARY KEY (server, item_id, quality)",
                "INSERT INTO market_normals(server, item_id, quality, normal) VALUES " +
                "('europe', 'T4_BOW', 1, 1234), ('europe', 'T5_CLOTH', 2, 5678);");

            await using (var store = new MarketStore(path))
            {
                var normals = await store.GetNormalsAsync("europe");
                Assert.Equal(2, normals.Count);

                var bow = normals[MarketQuote.KeyFor("T4_BOW", "", 1)];
                Assert.Equal("europe", bow.Server);
                Assert.Equal(1234L, bow.Normal);
                Assert.Equal(0, bow.Volume7d);
                Assert.Equal(DateTimeOffset.UnixEpoch, bow.ComputedUtc);

                var cloth = normals[MarketQuote.KeyFor("T5_CLOTH", "", 2)];
                Assert.Equal("europe", cloth.Server);
                Assert.Equal(5678L, cloth.Normal);
                Assert.Equal(0, cloth.Volume7d);
                Assert.Equal(DateTimeOffset.UnixEpoch, cloth.ComputedUtc);
            }

            Assert.Equal(2L, CountRows(path));
            // The rebuild produced the full canonical shape.
            Assert.True(HasColumn(path, "volume_7d"));
            Assert.True(HasColumn(path, "computed_utc"));

            // A second open sees all three columns, skips migration entirely, and does not
            // rebuild: the sentinel column added after the first open must survive untouched.
            AddSentinel(path);
            await using (var reopened = new MarketStore(path))
            {
                var again = await reopened.GetNormalsAsync("europe");
                Assert.Equal(2, again.Count);
                Assert.Equal(1234L, again[MarketQuote.KeyFor("T4_BOW", "", 1)].Normal);
            }
            Assert.True(HasColumn(path, "sentinel"));
            Assert.Equal(2L, CountRows(path));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task HalfMigratedNormalsMissingOnlyComputedAreRebuiltToo()
    {
        // The gate is on ANY of the three columns: `server` and `volume_7d` exist but
        // `computed_utc` does not. This shape must also be rebuilt so the read query works.
        var path = NewDbPath();
        try
        {
            CreateLegacyTable(path,
                "server TEXT NOT NULL DEFAULT 'europe', " +
                "item_id TEXT NOT NULL, quality INTEGER NOT NULL, normal INTEGER NOT NULL, " +
                "volume_7d REAL NOT NULL DEFAULT 0, " +
                "PRIMARY KEY (server, item_id, quality)",
                "INSERT INTO market_normals(server, item_id, quality, normal, volume_7d) VALUES " +
                $"('europe', 'T4_BOW', 1, 1234, 12.5), ('europe', 'T5_CLOTH', 2, 5678, 3.25);");

            await using var store = new MarketStore(path);
            var normals = await store.GetNormalsAsync("europe");

            Assert.Equal(2, normals.Count);
            var bow = normals[MarketQuote.KeyFor("T4_BOW", "", 1)];
            Assert.Equal(12.5, bow.Volume7d);
            Assert.Equal(DateTimeOffset.UnixEpoch, bow.ComputedUtc);
            var cloth = normals[MarketQuote.KeyFor("T5_CLOTH", "", 2)];
            Assert.Equal(3.25, cloth.Volume7d);
            Assert.Equal(DateTimeOffset.UnixEpoch, cloth.ComputedUtc);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task FullyMigratedNormalsTableIsNotRebuilt()
    {
        // A canonical table with all three columns plus an unrelated sentinel column proves the
        // fully migrated shape is not rebuilt: a rebuild would recreate the fixed schema and
        // drop the sentinel, but opening the store must leave it in place.
        var path = NewDbPath();
        var at = "2026-12-20T10:00:00.0000000+00:00";
        try
        {
            CreateLegacyTable(path,
                "server TEXT NOT NULL DEFAULT 'europe', " +
                "item_id TEXT NOT NULL, quality INTEGER NOT NULL, normal INTEGER NOT NULL, " +
                "volume_7d REAL NOT NULL DEFAULT 0, computed_utc TEXT NOT NULL, " +
                "sentinel TEXT NOT NULL DEFAULT 'keep', " +
                "PRIMARY KEY (server, item_id, quality)",
                "INSERT INTO market_normals(server, item_id, quality, normal, volume_7d, computed_utc) VALUES " +
                $"('europe', 'T4_BOW', 1, 1234, 12.5, '{at}'), " +
                $"('europe', 'T5_CLOTH', 2, 5678, 3.25, '{at}');");

            await using (var store = new MarketStore(path))
            {
                var normals = await store.GetNormalsAsync("europe");
                Assert.Equal(2, normals.Count);
                var bow = normals[MarketQuote.KeyFor("T4_BOW", "", 1)];
                Assert.Equal(12.5, bow.Volume7d);
                Assert.Equal(Parse(at), bow.ComputedUtc);
            }

            Assert.True(HasColumn(path, "sentinel"));
            Assert.Equal(2L, CountRows(path));
        }
        finally
        {
            Cleanup(path);
        }
    }
}
