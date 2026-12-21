using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>One assertion per sourced correction in the flip/BM/enchant wave.</summary>
public sealed class WaveSourcedTradeTests
{
    private const string ItemId = "T4_CLOTH";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    // --- Correction 9: fee rounding and multiplicative setup fee -------------------

    [Fact]
    public void FeesRoundUpOnceAndSetupUsesAfterTaxProceeds()
    {
        var (tax, setup) = FlipCalculator.Fees(1003, 0.08, FlipCalculator.SetupFeeRate);

        Assert.Equal(81, tax); // ceil(1003 * 0.08) = 81, not 80.24
        Assert.Equal(24, setup); // ceil((1003 - 81) * 0.025) = 24, not ceil(1003 * .025) = 26
    }

    [Fact]
    public void PostedOrderRevenueIsPriceTimesOneMinusTaxTimesOneMinusSetup()
    {
        var input = new FlipInput
        {
            ItemId = ItemId, BuyCity = "Bridgewatch", SellCity = "Black Market",
            BuyPrice = 1000, SellPrice = 1003,
            BuyPriceAt = Now, SellPriceAt = Now,
            Gesture = ExitGesture.PostSellOrder,
            TimePerAction = TimeSpan.FromHours(1),
            Filters = new FlipFilterOptions { MaxPriceAge = TimeSpan.Zero, MinVolume7d = 0, TrollMultiple = 1 }
        };
        var result = FlipCalculator.Calculate(input, Now);

        Assert.Equal(81, result.Tax);
        Assert.Equal(24, result.SetupFee);
        Assert.Equal(898, result.NetRevenue);
        Assert.Equal(-102, result.NetProfit); // a loss, so "IsAllowed" is false but math is exact
    }

    // --- Correction 11: BM-specific cap and documented tax assumption -------------

    [Fact]
    public void BlackMarketCapIsWiderThanTheGlobalNormalCap()
    {
        Assert.True(BlackMarketScanner.BlackMarketCapMultiple > PriceCleaner.HardCapMultiple);
        Assert.Equal(2.0, SourcedAssumptions.BlackMarketCapMultiple);
        Assert.Contains("unverified", SourcedAssumptions.BlackMarketTaxNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BlackMarketBidAboveOnePointFourTimesNormalIsNotTruncated()
    {
        var (store, client, catalog, time, root) = await ScanSetupAsync(ClothItems(), normal: 1000, bmBid: 1900);
        try
        {
            var scanner = new BlackMarketScanner(store, client, catalog, time);
            var results = await scanner.ScanAsync("europe", [ItemId], new AccountSettings(),
                new CharacterProfile(), TimeSpan.FromHours(1), TimeSpan.FromMinutes(10));

            var row = Assert.Single(results);
            Assert.Equal(1900, row.SellPrice); // 1.4x cap would have truncated this to 1400
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task BlackMarketTaxIsAConfigurableAssumption()
    {
        var (store, client, catalog, time, root) = await ScanSetupAsync(ClothItems(), normal: 1000, bmBid: 1900);
        try
        {
            var scanner = new BlackMarketScanner(store, client, catalog, time);
            var taxed = Assert.Single(await scanner.ScanAsync("europe", [ItemId], new AccountSettings(),
                new CharacterProfile(), TimeSpan.FromHours(1), TimeSpan.FromMinutes(10)));
            var zeroTax = Assert.Single(await scanner.ScanAsync("europe", [ItemId], new AccountSettings(),
                new CharacterProfile(), TimeSpan.FromHours(1), TimeSpan.FromMinutes(10),
                taxRateOverride: 0d));

            Assert.Equal(152, taxed.Tax); // ceil(1900 * 0.08), not the unverified 0% claim
            Assert.Equal(0, zeroTax.Tax);
            Assert.Equal(taxed.NetProfit + 152, zeroTax.NetProfit);
        }
        finally { Directory.Delete(root, true); }
    }

    // --- Correction 12: explicit daily bonus, 9:1 probability note ----------------

    [Fact]
    public void DailyBonusIsZeroByDefaultWithExplicitTenAndTwentyOverrides()
    {
        Assert.Equal(0, SourcedAssumptions.DailyBonusDefaultPercent);
        Assert.Equal(10, SourcedAssumptions.DailyBonusLowPercent);
        Assert.Equal(20, SourcedAssumptions.DailyBonusHighPercent);
        Assert.Equal(9, SourcedAssumptions.DailyBonusCommonDaysInTen); // 9:1 ten-percent vs twenty-percent
    }

    // --- Correction 13: enchant base price and setup-fee gesture -------------------

    [Fact]
    public async Task EnchantChainRequiresTheBasePrice()
    {
        var data = await LoadCraftCatalogAsync();
        var prices = new Dictionary<string, long>
        {
            ["T4_2H_BOW@1"] = 6000, ["T4_2H_BOW@2"] = 12000, ["T4_2H_BOW@3"] = 20000,
            ["T4_RUNE"] = 10, ["T4_SOUL"] = 20, ["T4_RELIC"] = 30
        };

        var missingBase = EnchantCalculator.CalculateChain("T4_2H_BOW", prices, data, false);
        Assert.False(missingBase.AllPricesKnown);
        Assert.Equal(0, missingBase.TotalProfit);

        prices["T4_2H_BOW"] = 1000;
        var priced = EnchantCalculator.CalculateChain("T4_2H_BOW", prices, data, false);
        Assert.True(priced.AllPricesKnown);
        Assert.True(priced.TotalProfit > 0);
    }

    [Fact]
    public async Task EnchantSetupFeeGestureIsAppliedToAfterTaxProceeds()
    {
        var data = await LoadCraftCatalogAsync();
        var prices = new Dictionary<string, long>
        {
            ["T4_2H_BOW"] = 1000, ["T4_2H_BOW@1"] = 6000, ["T4_RUNE"] = 10
        };
        var instant = EnchantCalculator.CalculateStep("T4_2H_BOW", "T4_2H_BOW@1", prices, data, false,
            options: EnchantTradeOptions.Default);
        var posted = EnchantCalculator.CalculateStep("T4_2H_BOW", "T4_2H_BOW@1", prices, data, false,
            options: new EnchantTradeOptions(MarketChannel.Instant, MarketChannel.Order));

        Assert.Equal(680, instant.Profit); // 6000 - 480 tax - 1000 base - 3840 runes
        Assert.Equal(138, instant.Profit - posted.Profit); // ceil((6000-480)*0.025) = 138
    }

    // --- Per-calculator channels/cities and live-vs-snapshot pricing ---------------

    [Fact]
    public void TradePreferencesResolvesPerCalculatorControls()
    {
        var account = new AccountSettings { Channels = MarketChannelPair.Default };
        var profile = new CharacterProfile
        {
            City = "Bridgewatch",
            CalculatorChannels = new Dictionary<string, MarketChannelPair>(StringComparer.Ordinal)
            {
                ["Flipper"] = new(MarketChannel.Instant, MarketChannel.Order)
            },
            CalculatorCities = new Dictionary<string, CityPair>(StringComparer.Ordinal)
            {
                ["Flipper"] = new("Lymhurst", "Caerleon")
            }
        };

        Assert.Equal(MarketChannel.Order, TradePreferences.Channels(profile, account, "Flipper").Sell);
        Assert.Equal("Lymhurst", TradePreferences.Cities(profile, "Flipper").Buy);
        Assert.Equal(MarketChannel.Instant, TradePreferences.Channels(profile, account, "Black Market").Sell);
    }

    [Fact]
    public void PriceFreshnessPrefersFreshLiveQuoteAndFallsBackToSnapshot()
    {
        var live = new FreshPrice(100, Now, "live");
        var snapshot = new FreshPrice(90, Now - TimeSpan.FromHours(5), "snapshot");

        Assert.Equal(100, PriceFreshness.Pick(Now, TimeSpan.FromHours(1), live, snapshot).Value);
        Assert.Equal(90, PriceFreshness.Pick(Now, TimeSpan.FromHours(1),
            new FreshPrice(0, null, "live"), snapshot).Value);
    }

    [Fact]
    public async Task FlipperScannerSkipsEnchantmentFourItems()
    {
        var items = """[{"UniqueName":"T4_CLOTH@4","LocalizedNames":{"EN-US":"Cloth"}}]""";
        var (store, client, catalog, time, root) = await ScanSetupAsync(items, normal: 1000, bmBid: 1900,
            itemId: "T4_CLOTH@4");
        try
        {
            var scanner = new FlipScanner(store, client, catalog, time);
            var results = await scanner.ScanAsync("europe", ["T4_CLOTH@4"], ["Caerleon"], ["Black Market"],
                new AccountSettings(), new CharacterProfile(), ExitGesture.FillBuyOrder, TimeSpan.FromHours(1));
            Assert.Empty(results);
        }
        finally { Directory.Delete(root, true); }
    }

    // --- Actual vs estimated profit side by side ----------------------------------

    [Fact]
    public void ActualBasisProducesTheActualProfitField()
    {
        var trades = new[]
        {
            new ActualTrade(1, Now, "Hero", ItemId, "buy", 10, 1000, "Bridgewatch", MarketChannel.Instant, "manual"),
            new ActualTrade(2, Now, "Hero", ItemId, "sell", 10, 1500, "Black Market", MarketChannel.Instant, "manual")
        };
        var basis = ActualCostBasis.From(trades);
        Assert.True(basis.HasBuy && basis.HasSell);

        var opportunity = new Opportunity("Flipper", "flip", ItemId, "Black Market", 4000, 40, 800, 1, 2, Now, 1)
            with { ActualProfit = basis.SellPrice!.Value - basis.BuyPrice!.Value, ProfitBasis = "Actual" };
        Assert.Equal(4000, opportunity.ExpectedProfit);
        Assert.Equal(500, opportunity.ActualProfit);
        Assert.Equal("Actual", opportunity.ProfitBasis);
    }

    // --- Fixtures -------------------------------------------------------------------

    private static string ClothItems() =>
        "[{\"UniqueName\":\"" + ItemId + "\",\"LocalizedNames\":{\"EN-US\":\"Cloth\"}}]";

    private static async Task<(MarketStore Store, AodpClient Client, ItemCatalog Catalog,
        FakeTimeSource Time, string Root)> ScanSetupAsync(string items, long normal, long bmBid,
        string itemId = ItemId)
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        await File.WriteAllTextAsync(Path.Combine(root, "data", DatasetNames.Items), items);
        await File.WriteAllTextAsync(Path.Combine(root, "data", DatasetNames.World), "[]");
        await File.WriteAllTextAsync(Path.Combine(root, "data", DatasetNames.JournalItems),
            "{\"items\":[],\"resval\":{\"" + itemId + "\":16}}");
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
        var catalog = await ItemCatalog.LoadAsync(new DatasetRepository(
            new HttpClient(new StubHttpHandler("[]")), options));
        var time = new FakeTimeSource(Now);
        var store = new MarketStore(":memory:");
        // No snapshot quotes: the scanner goes to the orderbook, where the raw BM bid
        // is still intact (a stored snapshot bid would already be capped at 1.4×).
        var handler = new StubHttpHandler(request =>
            request.RequestUri!.AbsoluteUri.Contains("/orderbook/", StringComparison.Ordinal)
                ? StubHttpHandler.Json($$"""
                    [{"item_id":"{{itemId}}","city":"Caerleon","quality":1,
                      "sell":[{"price":1000,"amount":5,"updated_at":"2026-12-18T11:55:00"}],"buy":[]},
                     {"item_id":"{{itemId}}","city":"Black Market","quality":1,
                      "sell":[],"buy":[{"price":{{bmBid}},"amount":8,"updated_at":"2026-12-18T11:55:00"}]}]
                    """)
                : StubHttpHandler.Json("[]"));
        var client = new AodpClient(new HttpClient(handler), store, new AodpRateLimiter(time), time);
        await store.SetNormalsAsync("europe", [new MarketNormal("europe", itemId, 1, normal, 0, Now)]);
        return (store, client, catalog, time, root);
    }

    private static async Task<CraftCatalog> LoadCraftCatalogAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"albionprofit-enchant-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Items),
            """[{"UniqueName":"T4_2H_BOW","LocalizedNames":{"EN-US":"Bow"}},{"UniqueName":"T4_RUNE","LocalizedNames":{"EN-US":"Rune"}},{"UniqueName":"T4_SOUL","LocalizedNames":{"EN-US":"Soul"}},{"UniqueName":"T4_RELIC","LocalizedNames":{"EN-US":"Relic"}}]""");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.World), "[]");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.JournalItems),
            """{"items":[],"resval":{}}""");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Recipes), """{"items":{},"batch":{}}""");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.CraftMeta),
            """
            {"items":{"T4_2H_BOW@1":{"iv":1024,"fc":3001,"ur":["T4_RUNE",384]},
                      "T4_2H_BOW@2":{"iv":2048,"fc":5252,"ur":["T4_SOUL",384]},
                      "T4_2H_BOW@3":{"iv":4096,"fc":9191,"ur":["T4_RELIC",0]}}}
            """);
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
}
