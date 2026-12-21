using AlbionProfit.App.Profile;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Upgrade-matrix coverage for the one-off character_profile import. A legacy row whose
/// columns are all NULL used to throw in GetString/GetInt64/GetDouble on every startup and
/// made the migration retry forever. These tests assert the documented defaults and that a
/// second open is still clean (the import is idempotent).
/// </summary>
public sealed class UpgradeMatrixProfileTests
{
    private static string NewDb() =>
        Path.Combine(Path.GetTempPath(), $"albionprofit-upgrade-profile-{Guid.NewGuid():N}.db");

    [Fact]
    public async Task LegacyRowWithNullColumnsMigratesToDocumentedDefaults()
    {
        var path = NewDb();
        try
        {
            // The widest known legacy shape: every column the import may read is present,
            // but the row supplies NULL for all of them.
            CreateLegacyProfile(path, classicShape: false);

            await using var store = new ProfileStore(path);
            var state = await store.LoadStateAsync();

            AssertDefaults(state);
            AssertLegacyTableDropped(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LegacyClassicShapeWithNullColumnsMigratesAndSecondOpenIsIdempotent()
    {
        var path = NewDb();
        try
        {
            // The narrow historical shape (no player_id/materials/doability/preferences
            // columns at all). Absent columns must fall back to their CREATE TABLE defaults
            // just like NULL ones do.
            CreateLegacyProfile(path, classicShape: true);

            await using (var store = new ProfileStore(path))
            {
                AssertDefaults(await store.LoadStateAsync());
                AssertLegacyTableDropped(path);
            }

            await using var reopened = new ProfileStore(path);
            AssertDefaults(await reopened.LoadStateAsync());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void CreateLegacyProfile(string path, bool classicShape)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();

        var columns = classicShape
            ? """
                id INTEGER PRIMARY KEY, server TEXT, premium INTEGER, tax_rate REAL,
                character_name TEXT, focus_pool INTEGER, city TEXT, budget REAL,
                carry_weight REAL, island_size INTEGER, tier_caps TEXT, enchant_caps TEXT,
                spec_levels TEXT, laborer_counts TEXT
                """
            : """
                id INTEGER PRIMARY KEY, server TEXT, premium INTEGER, tax_rate REAL,
                character_name TEXT, player_id TEXT, wallet_silver INTEGER, materials TEXT,
                only_affordable INTEGER, doability TEXT, focus_pool INTEGER, city TEXT,
                budget REAL, carry_weight REAL, island_size INTEGER, tier_caps TEXT,
                enchant_caps TEXT, spec_levels TEXT, laborer_counts TEXT, preferences TEXT
                """;

        using var create = connection.CreateCommand();
        create.CommandText = $"CREATE TABLE character_profile ({columns});";
        create.ExecuteNonQuery();

        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO character_profile (id) VALUES (1);";
        insert.ExecuteNonQuery();
    }

    private static void AssertDefaults(ProfileState state)
    {
        Assert.Equal("europe", state.Account.Server);
        Assert.False(state.Account.Premium);
        Assert.Equal(0.08, state.Account.DefaultTaxRate);

        var character = Assert.Single(state.Characters);
        Assert.Same(character, state.Active);
        Assert.Equal("Unnamed", character.Name);
        Assert.Equal("", character.PlayerId);
        Assert.Equal("Bridgewatch", character.City);
        Assert.Equal(30_000, character.FocusPool);
        Assert.Equal(1_000_000d, character.Budget);
        Assert.Equal(400d, character.CarryWeight);
        Assert.Equal(1, character.IslandSize);
        Assert.False(character.Premium);
        Assert.False(character.OnlyAffordable);
        Assert.Equal(0L, character.WalletSilver);

        Assert.Empty(character.MaterialsOnHand);
        Assert.Empty(character.TierCaps);
        Assert.Empty(character.EnchantCaps);
        Assert.Empty(character.SpecLevels);
        Assert.Empty(character.LaborerCounts);
        Assert.Empty(character.LearnedPreferences);
        Assert.Empty(character.CalculatorChannels);
        Assert.Empty(character.CalculatorCities);

        Assert.NotNull(character.Filters);
        Assert.False(character.Filters!.Master);
        Assert.False(character.Filters.Affordability);
    }

    private static void AssertLegacyTableDropped(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'character_profile'";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }
}
