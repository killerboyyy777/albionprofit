using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Regressions for sourced math findings 7-11 and 23 (perf/sourced lane).</summary>
public sealed class PerfSourcedMathTests
{
    private const string Cloth = "T4_CLOTH";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    // --- 7: one grown animal, with product/offspring/meat booked separately --------

    private static IReadOnlyDictionary<string, long> ChickenPrices(long egg = 0, long meat = 0)
    {
        var prices = new Dictionary<string, long>
        {
            ["T3_FARM_CHICKEN_BABY"] = 5000,
            ["T3_FARM_CHICKEN_GROWN"] = 7000
        };
        if (egg > 0) prices["T3_EGG"] = egg;
        if (meat > 0) prices["T3_MEAT"] = meat;
        return prices;
    }

    private static IslandResult Pasture(IReadOnlyDictionary<string, long> prices,
        MarketChannel? buy = null, MarketChannel? sell = null, bool premium = false)
    {
        // Fort Sterling is the chicken's product-bonus city. No sell channel means an
        // instant fill, so the hand check below is not diluted by a posting fee.
        return IslandCalculator.Calculate(new IslandInput("T3_FARM_CHICKEN_BABY", "Fort Sterling",
            false, 0, 1, 30_000, prices, IslandCity: "Fort Sterling", Premium: premium,
            PostSell: false, BuyChannel: buy, SellChannel: sell));
    }

    [Fact]
    public void T3ChickenHandCheckIs8600GrossAnd7480Net()
    {
        var activity = IslandCatalog.Find("T3_FARM_CHICKEN_BABY")!;
        Assert.Equal(IslandCatalog.GrownAnimalsPerCycle, activity.BaseYield);
        Assert.Equal(1d, activity.BaseYield); // no longer 9 grown animals per cycle
        Assert.Equal("T3_EGG", activity.ProductItemId);
        Assert.Equal("T3_MEAT", activity.MeatItemId);

        var result = Pasture(ChickenPrices());
        Assert.Equal(1d, result.Yield);
        Assert.Equal(18d * 1.10, result.AnimalProductYield, 6); // 9 per 22 h over a 44 h cycle
        Assert.Equal(18d, result.MeatYield, 6);
        Assert.Equal(1.40d, result.OffspringYield, 6);
        Assert.Equal(0, result.AnimalProductRevenue); // eggs/meat ignored: no price
        Assert.Equal(0, result.MeatRevenue);
        Assert.Equal(1.40d * 5000, result.OffspringRevenue, 6);

        // 1 grown chicken (7000) + 1.4 baby chickens (7000) - baby (5000) - feed (400).
        Assert.Equal(8600d, result.Yield * 7000 + result.OffspringRevenue - 5000 - 400, 6);
        // Net at 8% sales tax: 14,000 × 0.92 − 5,400 = 7,480. The old 9× model gave
        // 9 × 7000 × 0.92 − 5400 = 52,560, an 85.8% overstatement.
        Assert.Equal(7480d, result.ProfitPerCycle, 6);
    }

    [Fact]
    public void PricedEggsAndMeatAreAddedToPastureRevenue()
    {
        var result = Pasture(ChickenPrices(egg: 100, meat: 200));
        // A 44 h livestock cycle yields 18 products (9 per 22 h), plus the 10% city bonus.
        Assert.Equal(18d * 1.10 * 100, result.AnimalProductRevenue, 6);
        Assert.Equal(18d * 200, result.MeatRevenue, 6);
        Assert.Equal(7480d + (1980d + 3600d) * 0.92, result.ProfitPerCycle, 6);
    }

    // --- 8: livestock grow in 44 h; only mounts follow the tier table -------------

    [Theory]
    [InlineData(3, "T3_FARM_CHICKEN_BABY")]
    [InlineData(4, "T4_FARM_GOAT_BABY")]
    [InlineData(5, "T5_FARM_GOOSE_BABY")]
    [InlineData(6, "T6_FARM_SHEEP_BABY")]
    [InlineData(7, "T7_FARM_PIG_BABY")]
    [InlineData(8, "T8_FARM_COW_BABY")]
    public void LivestockGrowInFortyFourHours(int tier, string id)
    {
        var mountHours = IslandCatalog.GrowthHoursFor(tier);
        Assert.Equal(mountHours / 2d, IslandCatalog.PremiumGrowthHoursFor(tier), 6);

        var activity = IslandCatalog.Find(id)!;
        Assert.Equal(tier, activity.Tier);
        Assert.Equal(44d, activity.CycleHours, 6);
        Assert.Equal(24d / 44d, activity.CyclesPerDay, 6);
    }

    // --- 9: setup fee is additive on gross ---------------------------------------

    [Fact]
    public void SetupFeeIsAdditiveOnGrossNotAfterTaxProceeds()
    {
        var (tax, setup) = FlipCalculator.Fees(100_000, 0.04, FlipCalculator.SetupFeeRate);
        Assert.Equal(4_000, tax);   // ceil(100,000 × 4%)
        Assert.Equal(2_500, setup); // ceil(100,000 × 2.5%), not 2,400 on 96,000
        Assert.Equal(93_500, 100_000 - tax - setup); // wiki Marketplace example

        var (smallTax, smallSetup) = FlipCalculator.Fees(1003, 0.08, FlipCalculator.SetupFeeRate);
        Assert.Equal(81, smallTax);
        Assert.Equal(26, smallSetup); // ceil(1003 × .025) = 26, not ceil(922 × .025) = 24
    }

    [Fact]
    public void IslandSellFeeIsAdditiveOnTheHarvestGross()
    {
        var prices = new Dictionary<string, long>
        {
            ["T3_FARM_WHEAT_SEED"] = 100,
            ["T3_WHEAT"] = 200,
            [IslandCatalog.EarthwormItemId] = 400
        };
        IslandResult Run(MarketChannel sell) => IslandCalculator.Calculate(new IslandInput(
            "T3_FARM_WHEAT_SEED", "Caerleon", false, 0, 1, 30_000, prices,
            IslandCity: "Caerleon", SellChannel: sell));

        var instant = Run(MarketChannel.Instant);
        var posted = Run(MarketChannel.Order);

        var gross = 4.5d * 9 * 200 + 0.9d * 400; // 8,460
        var seedCost = 9 * 100 * (1d - 0.60);     // 360
        Assert.Equal(gross * 0.92 - seedCost, instant.ProfitPerCycle, 6);
        Assert.Equal(212, posted.SellSetupFee); // ceil(8,460 × 2.5%)
        Assert.Equal(gross * 0.92 - 212 - seedCost, posted.ProfitPerCycle, 6);
    }

    // --- 10: the 2.5% also applies to posted buy orders --------------------------

    [Fact]
    public void PostedBuyLegPaysTheSetupFeeOnEveryCalculator()
    {
        Assert.Equal(FlipCalculator.SetupFeeRate,
            ChannelPricing.SetupFeeRate(new MarketChannelPair(MarketChannel.Order, MarketChannel.Instant)));
        Assert.Equal(2 * FlipCalculator.SetupFeeRate,
            ChannelPricing.SetupFeeRate(new MarketChannelPair(MarketChannel.Order, MarketChannel.Order)));

        // Island: posted seed/feed purchase.
        var island = IslandCalculator.Calculate(new IslandInput("T3_FARM_CHICKEN_BABY", "Fort Sterling",
            false, 0, 1, 30_000, ChickenPrices(), IslandCity: "Fort Sterling", PostSell: false,
            BuyChannel: MarketChannel.Order));
        Assert.Equal(135, island.BuySetupFee); // ceil((5000 + 400) × 2.5%)
        Assert.Equal(7480d - 135, island.ProfitPerCycle, 6);

        // Transport: posted buy order widens the haul's cost.
        var route = new TransportRoute("Bridgewatch", "Caerleon", Cloth, 1000, 1200, 1, 10, 0,
            false, false, TimeSpan.FromHours(1), 0, BuyChannel: MarketChannel.Order);
        var haul = TransportCalculator.Calculate(route);
        Assert.Equal(250, haul.BuySetupFee); // ceil(10 × 1000 × 2.5%)
        Assert.Equal(2000 - 960 - 250, haul.NetProfit, 6);
        var instantHaul = TransportCalculator.Calculate(route with { BuyChannel = MarketChannel.Instant });
        Assert.Equal(0, instantHaul.BuySetupFee);
        Assert.Equal(250, instantHaul.NetProfit - haul.NetProfit, 6);
    }

    [Fact]
    public async Task CraftingPostedBuyOrderAddsTheFeeToMaterialCost()
    {
        var data = await MinimalCraftCatalogAsync();
        var materialPrices = new Dictionary<string, long>(StringComparer.Ordinal) { ["T4_PLANKS"] = 100 };
        var input = new CraftInput
        {
            ItemId = "T4_CLOTH", City = "Lymhurst", MaterialPrices = materialPrices,
            Channels = new MarketChannelPair(MarketChannel.Order, MarketChannel.Instant)
        };
        var posted = CraftingCalculator.Calculate(input, data);
        var instant = CraftingCalculator.Calculate(input with { Channels = MarketChannelPair.Default }, data);

        // The 18 base production bonus gives RRR = 18/118, so the material spend is
        // 20,000 × (1 − 18/118) = 16,949.15 and the buy fee is ceil(×2.5%) = 424.
        Assert.Equal(424, posted.BuySetupFee);
        Assert.Equal(0, instant.BuySetupFee);
        Assert.Equal(424, posted.TotalSilverCost - instant.TotalSilverCost, 6);
        Assert.Equal(424, posted.CostPerUnit - instant.CostPerUnit, 6);
    }

    // --- 11: the BM 2× cap is applied when stored snapshot quotes are read --------

    [Fact]
    public void BlackMarketCleanerUsesTheWiderCapAndFlagsTruncation()
    {
        var cleaner = new PriceCleaner();
        Assert.Equal(1900, cleaner.BlackMarket(1900, null, null, 1000).Value);
        Assert.Equal(2000, cleaner.BlackMarket(2500, null, null, 1000).Value);
        Assert.True(cleaner.BlackMarket(2500, null, null, 1000).Capped);
        Assert.True(PriceCleaner.HardCapMultiple < SourcedAssumptions.BlackMarketCapMultiple);
    }

    [Fact]
    public async Task MarketStoreReadsStoredBlackMarketBidsWithTheBmCap()
    {
        var time = new FakeTimeSource(Now);
        await using var store = new MarketStore(":memory:", time);
        await store.SetNormalsAsync("europe", [
            new MarketNormal("europe", Cloth, 1, 1000, 0, Now),
            new MarketNormal("europe", Cloth, 2, 1000, 0, Now)
        ]);
        await store.UpsertQuotesAsync([Bid(1900), Bid(2500, quality: 2)]);

        var quotes = await store.GetQuotesAsync("europe", [Cloth], ["Black Market"], [1, 2]);
        var first = Assert.Single(quotes, q => q.Quality == 1);
        Assert.Equal(1900, first.BuyPriceMax); // a 1.4× read cap would have given 1,400
        var second = Assert.Single(quotes, q => q.Quality == 2);
        Assert.Equal(2000, second.BuyPriceMax); // 2.5k truncated at the documented 2× cap
    }

    [Fact]
    public async Task BlackMarketScannerKeepsSnapshotBidsAboveOnePointFourTimesNormal()
    {
        var (store, client, catalog, time, root) = await ScanSetupAsync(1900);
        try
        {
            var scanner = new BlackMarketScanner(store, client, catalog, time);
            var result = Assert.Single(await scanner.ScanAsync("europe", [Cloth], new AccountSettings(),
                new CharacterProfile(), TimeSpan.FromHours(1), TimeSpan.FromMinutes(10)));

            Assert.Equal(1900, result.SellPrice);
            Assert.Equal("snapshot", result.PriceSource);
        }
        finally { Directory.Delete(root, true); }
    }

    private static MarketQuote Bid(long bid, int quality = 1) =>
        new("europe", Cloth, "Black Market", quality, 1000, Now, bid, Now, Now, QuoteSource.Rest,
            (Now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds());

    private static async Task<(MarketStore Store, AodpClient Client, ItemCatalog Catalog,
        FakeTimeSource Time, string Root)> ScanSetupAsync(long bmBid)
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-perf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        await File.WriteAllTextAsync(Path.Combine(root, "data", DatasetNames.Items),
            "[{\"UniqueName\":\"" + Cloth + "\",\"LocalizedNames\":{\"EN-US\":\"Cloth\"}}]");
        await File.WriteAllTextAsync(Path.Combine(root, "data", DatasetNames.World), "[]");
        await File.WriteAllTextAsync(Path.Combine(root, "data", DatasetNames.JournalItems),
            """{"items":[],"resval":{"T4_CLOTH":16}}""");
        var options = new DatasetOptions
        {
            DataDirectory = Path.Combine(root, "data"),
            Sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [DatasetNames.Items] = "fixture://items",
                [DatasetNames.World] = "fixture://world",
                [DatasetNames.JournalItems] = "fixture://journal"
            }
        };
        var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), options);
        var catalog = await ItemCatalog.LoadAsync(repository);
        var time = new FakeTimeSource(Now);
        var store = new MarketStore(":memory:", time);
        var client = new AodpClient(new HttpClient(new StubHttpHandler("[]")), store,
            new AodpRateLimiter(time), time);
        await store.SetNormalsAsync("europe", [new MarketNormal("europe", Cloth, 1, 1000, 0, Now)]);
        // Both quotes are fresh, so the scanner reads the stored snapshots instead of
        // going to the orderbook; this is the path that used to cap bids at 1.4×.
        await store.UpsertQuotesAsync([
            new MarketQuote("europe", Cloth, "Caerleon", 1, 1000, Now, 900, Now, Now,
                QuoteSource.Rest, (Now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds()),
            new MarketQuote("europe", Cloth, "Black Market", 1, 1000, Now, bmBid, Now, Now,
                QuoteSource.Rest, (Now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds())
        ]);
        return (store, client, catalog, time, root);
    }

    private static async Task<CraftCatalog> MinimalCraftCatalogAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"albionprofit-craft-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Items),
            """[{"UniqueName":"T4_CLOTH","LocalizedNames":{"EN-US":"Cloth"}}]""");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.World), "[]");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.JournalItems),
            """{"items":[],"resval":{"T4_PLANKS":16}}""");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Recipes),
            """{"items":{"T4_CLOTH":[["T4_PLANKS",200]]},"batch":{}}""");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.CraftMeta),
            """{"items":{"T4_CLOTH":{"iv":16,"fc":400,"jb":"H"}}}""");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Journals),
            """{"tiers":{},"fpr":{},"branches":{},"prices":{}}""");
        var options = new DatasetOptions
        {
            DataDirectory = dir,
            Sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [DatasetNames.Items] = "fixture://items",
                [DatasetNames.World] = "fixture://world",
                [DatasetNames.JournalItems] = "fixture://journal",
                [DatasetNames.Recipes] = "fixture://recipes",
                [DatasetNames.CraftMeta] = "fixture://meta",
                [DatasetNames.Journals] = "fixture://journals"
            }
        };
        var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), options);
        var items = await ItemCatalog.LoadAsync(repository);
        return await CraftCatalog.LoadAsync(repository, items);
    }

    // --- 23: Premium focus income -------------------------------------------------

    [Fact]
    public void PremiumAddsTenThousandFocusPerDayToTheWateringBudget()
    {
        Assert.Equal(10_000d, IslandCalculator.PremiumFocusIncomePer24h);

        IslandResult Run(bool premium) => IslandCalculator.Calculate(new IslandInput(
            "T3_FARM_WHEAT_SEED", "Caerleon", true, 0, 4, 35_000, new Dictionary<string, long>
            {
                ["T3_FARM_WHEAT_SEED"] = 100,
                ["T3_WHEAT"] = 200
            }, IslandCity: "Caerleon", Premium: premium));

        var plain = Run(false);
        var premium = Run(true);

        // 4 plots × 9 plants × 1000 focus = 36,000: over the stored 35,000 pool.
        Assert.False(plain.FocusAvailable);
        Assert.Equal(0, plain.FocusCost);
        // Premium's 10,000/day raises the budget to 45,000, so the same watering fits.
        Assert.True(premium.FocusAvailable);
        Assert.Equal(36_000, premium.FocusCost, 6);
    }
}
