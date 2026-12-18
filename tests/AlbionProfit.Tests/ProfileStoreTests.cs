using AlbionProfit.App.Profile;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class ProfileStoreTests
{
    private static string NewDb() => Path.Combine(Path.GetTempPath(), $"albionprofit-profile-{Guid.NewGuid():N}.db");

    [Fact]
    public async Task CharactersAreIsolatedAndTheActiveOnePersists()
    {
        var path = NewDb();
        try
        {
            await using (var store = new ProfileStore(path))
            {
                await store.SaveAccountAsync(new AccountSettings
                {
                    Server = "europe", Premium = true, DefaultTaxRate = 0.04
                });

                await store.SaveCharacterAsync(new CharacterProfile
                {
                    Name = "Alice", PlayerId = "alice-id", FocusPool = 30_000, City = "Bridgewatch",
                    TierCaps = new Dictionary<string, int> { ["weapons"] = 8 },
                    SpecLevels = new Dictionary<string, int> { ["weapons"] = 100 },
                    LearnedPreferences = new Dictionary<string, string> { ["flipper"] = "bm" }
                });
                await store.SaveCharacterAsync(new CharacterProfile
                {
                    Name = "Bob", PlayerId = "bob-id", FocusPool = 10_000, City = "Caerleon",
                    TierCaps = new Dictionary<string, int> { ["weapons"] = 4 },
                    SpecLevels = new Dictionary<string, int> { ["crafting"] = 40 }
                });
                await store.SetActiveAsync("Bob");
            }

            await using var reopened = new ProfileStore(path);
            var state = await reopened.LoadStateAsync();

            Assert.Equal("europe", state.Account.Server);
            Assert.True(state.Account.Premium);
            Assert.Equal(0.04, state.Account.DefaultTaxRate);
            Assert.Equal(2, state.Characters.Count);
            Assert.Equal("Bob", state.Active?.Name);

            var alice = state.Characters.Single(c => c.Name == "Alice");
            var bob = state.Characters.Single(c => c.Name == "Bob");
            Assert.Equal("alice-id", alice.PlayerId);
            Assert.Equal(8, alice.TierCaps["weapons"]);
            Assert.Equal(100, alice.SpecLevels["weapons"]);
            Assert.Equal("bm", alice.LearnedPreferences["flipper"]);
            Assert.Equal(4, bob.TierCaps["weapons"]);
            Assert.False(bob.SpecLevels.ContainsKey("weapons"));
            Assert.Equal("Caerleon", bob.City);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task DeletingTheActiveCharacterLeavesAnotherActive()
    {
        var path = NewDb();
        try
        {
            await using var store = new ProfileStore(path);
            await store.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await store.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            await store.SetActiveAsync("Bob");

            await store.DeleteCharacterAsync("Bob");
            var state = await store.LoadStateAsync();

            Assert.Single(state.Characters);
            Assert.Equal("Alice", state.Active?.Name);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LegacySingleProfileMigratesIntoAccountAndCharacter()
    {
        var path = NewDb();
        try
        {
            await using (var old = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                old.Open();
                using var create = old.CreateCommand();
                create.CommandText = """
                    CREATE TABLE character_profile (
                        id INTEGER PRIMARY KEY, server TEXT, premium INTEGER, tax_rate REAL,
                        character_name TEXT, focus_pool INTEGER, city TEXT, budget REAL,
                        carry_weight REAL, island_size INTEGER, tier_caps TEXT, enchant_caps TEXT,
                        spec_levels TEXT, laborer_counts TEXT);
                    """;
                create.ExecuteNonQuery();
                using var insert = old.CreateCommand();
                insert.CommandText = """
                    INSERT INTO character_profile VALUES
                    (1,'europe',1,0.04,'Legacy',20000,'Martlock',500000,350,2,'{"weapons":7}','{}','{"crafting":60}','{}');
                    """;
                insert.ExecuteNonQuery();
            }

            await using var store = new ProfileStore(path);
            var state = await store.LoadStateAsync();

            Assert.True(state.Account.Premium);
            Assert.Equal(0.04, state.Account.DefaultTaxRate);
            Assert.Equal("Legacy", state.Active?.Name);
            Assert.Equal(7, state.Active!.TierCaps["weapons"]);
            Assert.Equal(60, state.Active.SpecLevels["crafting"]);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
