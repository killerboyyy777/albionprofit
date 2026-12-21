using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class IntegrationPassTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CityAskIsCappedAndSpikeIsReported()
    {
        var cleaner = new PriceCleaner();
        var result = cleaner.CleanAsk(2000, 1000, Now, Now, PriceKind.CityAsk);

        Assert.Equal(1400, result.Value);
        Assert.Equal(100, result.SpikePercent, 6);
        Assert.True(result.Capped);
        Assert.False(result.Suspicious);
    }

    [Fact]
    public void FloorSuspiciousAndStaleOrdersAreRejected()
    {
        var cleaner = new PriceCleaner();
        Assert.True(cleaner.CleanAsk(400, 1000, Now, Now, PriceKind.CityAsk).Suspicious);
        var stale = cleaner.CleanAsk(1000, 1000, Now - TimeSpan.FromHours(25), Now, PriceKind.CityAsk);
        Assert.Equal(0, stale.Value);
        Assert.Equal("stale", stale.Source);
        var artifact = cleaner.CleanAsk(1000, 1000, Now - TimeSpan.FromHours(48), Now,
            PriceKind.CityAsk, artifact: true);
        Assert.Equal(1000, artifact.Value);
        Assert.Equal(77, cleaner.CleanAsk(1000, 1000, Now, Now, PriceKind.CityAsk, manual: 77).Value);
    }

    [Fact]
    public void MaterialAsksBelowTheTrustThresholdFallBackToNormal()
    {
        var cleaner = new PriceCleaner();
        var result = cleaner.CleanAsk(1100, 1000, Now, Now, PriceKind.MaterialAsk);
        Assert.Equal(1000, result.Value);
        var trusted = cleaner.CleanAsk(1400, 1000, Now, Now, PriceKind.MaterialAsk);
        Assert.Equal(1400, trusted.Value);
    }

    [Fact]
    public void BlackMarketPriorityAndCap()
    {
        var cleaner = new PriceCleaner();
        Assert.Equal("bm-live", cleaner.BlackMarket(1200, 1100, 1050, 1000).Source);
        // Black Market bids use a wider BM-specific cap instead of the city 1.4× cap.
        Assert.Equal(2000, cleaner.BlackMarket(2000, 1100, 1050, 1000).Value);
        Assert.Equal("bm-7d", cleaner.BlackMarket(null, null, 900, 1000).Source);
    }

    [Fact]
    public void MonthlyNormalUsesDailyMedianAcrossCities()
    {
        var data = new List<DailyCityAverage>();
        for (var day = 5; day >= 1; day--)
            foreach (var city in new[] { "Bridgewatch", "Lymhurst", "Martlock" })
                data.Add(new DailyCityAverage(city, Now.AddDays(-day), 100 + (city == "Lymhurst" ? 20 : 0), 500));

        Assert.Equal(100, PriceCleaner.MonthlyNormal(data, Now));
        Assert.Equal(2500, PriceCleaner.Volume7d(data, Now));
    }

    [Fact]
    public void DailyBonusIsAddedInsideProductionBonus()
    {
        var data = CraftCatalogForTests();
        var result = CraftingCalculator.Calculate(new CraftInput
        {
            ItemId = "T4_CLOTH", DailyBonus = 10,
            MaterialPrices = new Dictionary<string, long> { ["T4_WOOD"] = 10 }
        }, data);

        Assert.Equal(28, result.ProductionBonus); // 18 + 10
        Assert.Equal(28d / 128d, result.Rrr, 6);
    }

    [Fact]
    public async Task PremiumPersistsPerCharacterAndChangesTax()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-premium-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new ProfileStore(path))
            {
                await store.SaveCharacterAsync(new CharacterProfile { Name = "Alice", Premium = true });
            }
            await using var reopened = new ProfileStore(path);
            Assert.True((await reopened.LoadStateAsync()).Active!.Premium);

            var route = new TransportRoute("A", "B", "T4_CLOTH", 100, 200, 1, 10, 1000, true, false,
                TimeSpan.FromHours(1), 1);
            Assert.Equal(80, TransportCalculator.Calculate(route).Tax); // 10 units * 200 * 4%
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DoabilityChecksAffordabilityCapsAndMaterials()
    {
        var service = new DoabilityService(id => id == "T4_CLOTH" ? (4, 0, "refining") : (8, 0, "weapons"));
        var profile = new CharacterProfile
        {
            OnlyAffordable = true, WalletSilver = 100,
            TierCaps = new Dictionary<string, int> { ["weapons"] = 5 },
            MaterialsOnHand = new Dictionary<string, long> { ["T4_WOOD"] = 2 }
        };
        var opportunity = new Opportunity("Crafting", "craft", "T8_BOW", "BM", 50, 10, 50, 1, 1, Now, 1, 101);

        var verdict = service.Evaluate(opportunity, profile);
        Assert.False(verdict.Allowed);
        Assert.Contains("Not affordable", verdict.Reasons);


        var exact = service.Evaluate(opportunity with { RequiredSilver = 100, ItemId = "T4_CLOTH" }, profile);
        Assert.True(exact.Allowed);

        var withMaterials = service.Evaluate(opportunity with
        {
            ItemId = "T4_CLOTH", RequiredSilver = 500,
            RequiredMaterials = new[] { "T4_WOOD" }
        }, profile);
        Assert.True(withMaterials.Allowed);
        var disabled = new CharacterProfile { OnlyAffordable = false, WalletSilver = 100 };
        Assert.Empty(service.Evaluate(opportunity, disabled).Reasons);
    }

    [Fact]
    public async Task WalletEventUpdatesProfileAndJournal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wallet-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice", WalletSilver = 1000 });
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");

            var bus = new EventBus();
            var handler = new WalletHandler(profiles, state, new JournalService(journal), tracker);
            bus.Subscribe<WalletChangedEvent>(domainEvent => _ = handler.HandleAsync(domainEvent));
            await bus.PublishAsync(new WalletChangedEvent("Alice", 1500, Now));

            Assert.Equal(1500, (await profiles.LoadStateAsync()).Active!.WalletSilver);
            Assert.Single(await journal.ListAsync(JournalPeriod.Session, tracker.CurrentSessionId, "Alice"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PositionSizingAndWarningFlagsFollowTheBrief()
    {
        Assert.Equal(10, OptimizationHelpers.PositionQuantity(1000, 100, 1000));
        Assert.Equal(5, OptimizationHelpers.PositionQuantity(1000, 100, 1000, ageHours: 24));
        Assert.Equal(3, OptimizationHelpers.PositionQuantity(1000, 100, 30));
        var warnings = OptimizationHelpers.Warnings(350, 30, 70, 100);
        Assert.Contains("Margin over 300%", warnings);
        Assert.Contains("Price spike over 25%", warnings);
        Assert.Contains("Monthly swing over 60%", warnings);
    }

    [Fact]
    public void TeleportFeeIsSubtractedFromTransportNet()
    {
        var route = new TransportRoute("A", "B", "T4_CLOTH", 100, 200, 1, 10, 1000, false, false,
            TimeSpan.FromHours(1), 1, TeleportFee: 20);
        var result = TransportCalculator.Calculate(route);
        Assert.Equal(840, result.NetProfit); // 10 * (200 - 100 - 16 tax)
        Assert.Equal(820, result.NetAfterTeleport);
    }

    private static CraftCatalog CraftCatalogForTests()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"albionprofit-bonus-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, DatasetNames.Items),
            """[{"UniqueName":"T4_CLOTH","LocalizedNames":{"EN-US":"Cloth"}},{"UniqueName":"T4_WOOD","LocalizedNames":{"EN-US":"Wood"}}]""");
        File.WriteAllText(Path.Combine(dir, DatasetNames.World), "[]");
        File.WriteAllText(Path.Combine(dir, DatasetNames.JournalItems),
            """{"items":[],"resval":{"T4_WOOD":4}}""");
        File.WriteAllText(Path.Combine(dir, DatasetNames.Recipes), """{"items":{"T4_CLOTH":[["T4_WOOD",2]]},"batch":{}}""");
        File.WriteAllText(Path.Combine(dir, DatasetNames.CraftMeta), """{"items":{"T4_CLOTH":{"iv":16}}}""");
        File.WriteAllText(Path.Combine(dir, DatasetNames.Journals), "{}");
        var options = new DatasetOptions
        {
            DataDirectory = dir,
            Sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [DatasetNames.Items] = "fixture://items", [DatasetNames.World] = "fixture://world",
                [DatasetNames.JournalItems] = "fixture://journal", [DatasetNames.Recipes] = "fixture://recipes",
                [DatasetNames.CraftMeta] = "fixture://meta", [DatasetNames.Journals] = "fixture://journals"
            }
        };
        var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), options);
        return CraftCatalog.LoadAsync(repository, ItemCatalog.LoadAsync(repository).GetAwaiter().GetResult())
            .GetAwaiter().GetResult();
    }
}

