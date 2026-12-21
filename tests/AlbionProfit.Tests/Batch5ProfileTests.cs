using System.Collections.ObjectModel;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Batch 5: the profile owns the per-character values the Transport/Island tabs used
/// to keep locally, and the optimizer resolves exactly what those tabs show.
/// </summary>
[Collection("StaticAppServices")]
public sealed class Batch5ProfileTests
{
    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found.");
            return dir.FullName;
        }
    }

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    private static string NewDb() => Path.Combine(Path.GetTempPath(), $"albionprofit-batch5-{Guid.NewGuid():N}.db");

    /// <summary>A characters table from before trip/risk/worm columns existed.</summary>
    private static void CreateLegacyShapedDb(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE account_settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                server TEXT NOT NULL DEFAULT 'europe',
                premium INTEGER NOT NULL DEFAULT 0,
                default_tax REAL NOT NULL DEFAULT 0.08
            );
            INSERT INTO account_settings(id, server, premium, default_tax) VALUES (1, 'europe', 0, 0.08);
            CREATE TABLE characters (
                name TEXT PRIMARY KEY,
                player_id TEXT NOT NULL DEFAULT '',
                premium INTEGER NOT NULL DEFAULT 0,
                wallet_silver INTEGER NOT NULL DEFAULT 0,
                materials TEXT NOT NULL DEFAULT '{}',
                only_affordable INTEGER NOT NULL DEFAULT 0,
                doability TEXT NOT NULL DEFAULT '{}',
                focus_pool INTEGER NOT NULL DEFAULT 30000,
                city TEXT NOT NULL DEFAULT 'Bridgewatch',
                budget REAL NOT NULL DEFAULT 1000000,
                carry_weight REAL NOT NULL DEFAULT 400,
                island_size INTEGER NOT NULL DEFAULT 1,
                tier_caps TEXT NOT NULL DEFAULT '{}',
                enchant_caps TEXT NOT NULL DEFAULT '{}',
                spec_levels TEXT NOT NULL DEFAULT '{}',
                laborer_counts TEXT NOT NULL DEFAULT '{}',
                preferences TEXT NOT NULL DEFAULT '{}',
                is_active INTEGER NOT NULL DEFAULT 0,
                updated_utc TEXT NOT NULL
            );
            INSERT INTO characters(name, is_active, updated_utc)
            VALUES ('Alice', 1, '2020-01-01T00:00:00Z');
            """;
        command.ExecuteNonQuery();
    }

    private static void SetService(string name, object? value) =>
        typeof(AppServices).GetProperty(name)!.GetSetMethod(true)!.Invoke(null, [value]);

    // Finding 1: the tab's displayed tax is the account rate, not the calculator default.
    [Fact]
    public void Finding1_TransportTabPassesResolvedTaxRateToRoute()
    {
        var source = Source("ViewModels", "TransportViewModel.cs");
        var start = source.IndexOf("var route = new TransportRoute(", StringComparison.Ordinal);
        Assert.True(start >= 0, "TransportViewModel must build a TransportRoute.");
        var end = source.IndexOf(");", start, StringComparison.Ordinal);
        var routeBlock = source[start..end];
        Assert.Contains("TaxRate: taxRate", routeBlock);
        Assert.Contains("var taxRate = TaxResolver.RateFor(AppServices.Premium, AppServices.Account.DefaultTaxRate);", source);

        // A 5% account rate on ten 2,000-silver sales: 1,000 tax, where the old route
        // without a TaxRate silently used 8% and showed 1,600.
        static TransportResult Evaluate(double? taxRate) => TransportCalculator.Calculate(new TransportRoute(
            "Bridgewatch", "Caerleon", "T4_CLOTH", 1_000, 2_000, 1, 10, 1_000_000,
            false, false, TimeSpan.FromHours(1), 1, TaxRate: taxRate));

        Assert.Equal(1_600, Evaluate(null).Tax, 6);
        Assert.Equal(1_000, Evaluate(0.05).Tax, 6);
        Assert.Equal(9_000, Evaluate(0.05).NetProfit, 6);
        Assert.Equal(0.05, TaxResolver.RateFor(false, 0.05), 6);
    }

    // Finding 3: trip hours and risk survive a legacy migration and a real file
    // round-trip, then drive the optimizer's destination, risk and silver/hour.
    [Fact]
    public async Task Finding3_TripAndRiskRoundTripAndReachTheOptimizer()
    {
        var path = NewDb();
        try
        {
            CreateLegacyShapedDb(path);
            await using (var store = new ProfileStore(path))
            {
                var state = await store.LoadStateAsync();
                var alice = state.Characters.Single();
                Assert.Equal(1, alice.TripHours, 6);
                Assert.Equal(1, alice.RiskWeight, 6);
                Assert.False(alice.PremiumDoublesEarthworms);

                alice.TripHours = 2.5;
                alice.RiskWeight = 3.25;
                // The Transport sell city already lives in CalculatorCities; no new column.
                alice.CalculatorCities["Transport"] = new CityPair("Lymhurst", "Caerleon");
                await store.SaveCharacterAsync(alice);
            }

            await using (var reopened = new ProfileStore(path))
            {
                var state = await reopened.LoadStateAsync();
                var alice = state.Characters.Single();
                Assert.Equal(2.5, alice.TripHours, 6);
                Assert.Equal(3.25, alice.RiskWeight, 6);
                Assert.Equal("Caerleon", TradePreferences.Cities(alice, "Transport").Sell);

                // Whole-row saves use a detached clone: it must carry the new values too.
                var clone = ProfileStateAccess.Snapshot(alice);
                Assert.Equal(2.5, clone.TripHours, 6);
                Assert.Equal(3.25, clone.RiskWeight, 6);

                var result = OpportunityCollector.EvaluateTransport("T5_BAG", 10_000, 20_000, alice, false, 5.1);
                Assert.Equal("Lymhurst", result.From);
                Assert.Equal("Caerleon", result.To); // configured sell city, not Black Market
                Assert.Equal(3.25, result.RiskWeight, 6);
                Assert.Equal(result.NetProfit / 2.5d, result.SilverPerHour, 6);
            }

            var vm = Source("ViewModels", "TransportViewModel.cs");
            Assert.Contains("TripHours = profile.TripHours;", vm);
            Assert.Contains("RiskWeight = profile.RiskWeight;", vm);
            Assert.Contains("PersistProfileValue(profile => profile.TripHours = value);", vm);
            Assert.Contains("PersistProfileValue(profile => profile.RiskWeight = value);", vm);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Finding 4: the Island toggle is a persisted character value and the collector
    // passes it to the same calculator input instead of a hard-coded false.
    [Fact]
    public async Task Finding4_WormToggleRoundTripsAndReachesTheOptimizer()
    {
        var path = NewDb();
        try
        {
            CreateLegacyShapedDb(path);
            await using (var store = new ProfileStore(path))
                await store.SaveCharacterAsync(new CharacterProfile
                {
                    Name = "Alice", PremiumDoublesEarthworms = true
                });

            await using (var reopened = new ProfileStore(path))
            {
                var state = await reopened.LoadStateAsync();
                var alice = state.Characters.Single();
                Assert.True(alice.PremiumDoublesEarthworms);
                Assert.True(ProfileStateAccess.Snapshot(alice).PremiumDoublesEarthworms);

                var prices = new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["T3_FARM_WHEAT_SEED"] = 100,
                    ["T3_WHEAT"] = 200,
                    [IslandCatalog.EarthwormItemId] = 100
                };
                var account = new AccountSettings();
                var on = OpportunityCollector.IslandInputFor("T3_FARM_WHEAT_SEED", alice, account,
                    prices, prices, alice.PremiumDoublesEarthworms) with { Premium = true };
                var off = OpportunityCollector.IslandInputFor("T3_FARM_WHEAT_SEED", alice, account,
                    prices, prices, false) with { Premium = true };
                Assert.True(on.PremiumDoublesEarthworms);
                Assert.False(off.PremiumDoublesEarthworms);
                Assert.Equal(2 * IslandCalculator.Calculate(off).ByproductYield,
                    IslandCalculator.Calculate(on).ByproductYield, 6);
            }

            var collector = Source("Calc", "OpportunityCollector.cs");
            Assert.Contains("premiumDoublesEarthworms: profile.PremiumDoublesEarthworms", collector);
            var islandVm = Source("ViewModels", "IslandViewModel.cs");
            Assert.Contains("PremiumDoublesEarthworms = profile?.PremiumDoublesEarthworms ?? false;", islandVm);
            Assert.Contains("PersistProfileValue(profile => profile.PremiumDoublesEarthworms = value);", islandVm);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Finding 5: Premium is the active character's flag first, exactly as the tab
    // resolves it, so an account-only Premium no longer prices premium cycle times.
    [Fact]
    public void Finding5_IslandPremiumFollowsCharacterFirstFallback()
    {
        var previousState = AppServices.ProfileState;
        var previousSessions = AppServices.Sessions;
        try
        {
            var account = new AccountSettings { Premium = true };
            var character = new CharacterProfile { Name = "Alice", Premium = false };
            var state = new ProfileState(account, new ObservableCollection<CharacterProfile> { character }, character);
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), null);

            var prices = new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["T3_FARM_WHEAT_SEED"] = 100,
                ["T3_WHEAT"] = 200,
                [IslandCatalog.EarthwormItemId] = 100
            };
            var plain = OpportunityCollector.IslandInputFor("T3_FARM_WHEAT_SEED", character, account, prices, prices);
            Assert.False(AppServices.Premium);
            Assert.Equal(AppServices.Premium, plain.Premium);

            character.Premium = true;
            var premium = OpportunityCollector.IslandInputFor("T3_FARM_WHEAT_SEED", character, account, prices, prices);
            Assert.True(AppServices.Premium);
            Assert.Equal(AppServices.Premium, premium.Premium);

            var collector = Source("Calc", "OpportunityCollector.cs");
            Assert.Contains("AppServices.ActiveCharacter?.Premium ?? account.Premium", collector);
            Assert.DoesNotContain("profile.Premium || account.Premium", collector);
            Assert.Contains("Premium: AppServices.Premium", Source("ViewModels", "IslandViewModel.cs"));
        }
        finally
        {
            SetService(nameof(AppServices.ProfileState), previousState);
            SetService(nameof(AppServices.Sessions), previousSessions);
        }
    }
}
