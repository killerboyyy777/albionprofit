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

    // --- Correction 9: fee rounding and additive setup fee -------------------------

    [Fact]
    public void FeesRoundUpOnceAndSetupIsAdditiveOnGross()
    {
        var (tax, setup) = FlipCalculator.Fees(1003, 0.08, FlipCalculator.SetupFeeRate);

        Assert.Equal(81, tax); // ceil(1003 * 0.08) = 81, not 80.24
        Assert.Equal(26, setup); // ceil(1003 * 0.025) = 26
    }

    [Fact]
    public void PostedOrderRevenueSubtractsTaxAndSetupFromGross()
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
        Assert.Equal(26, result.SetupFee);
        Assert.Equal(896, result.NetRevenue);
        Assert.Equal(-104, result.NetProfit); // a loss, so "IsAllowed" is false but math is exact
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
    public async Task BlackMarketTaxOverrideCannotBypassTheLegalBand()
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
            // A non-positive override is discarded by the shared resolver, so the
            // unverified 0% claim still cannot leak into a margin.
            Assert.Equal(152, zeroTax.Tax);
            Assert.Equal(taxed.NetProfit, zeroTax.NetProfit);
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
    public async Task EnchantSetupFeeGestureIsAdditiveOnGross()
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
        Assert.Equal(150, instant.Profit - posted.Profit); // ceil(6000 * 0.025) = 150
    }

    // --- Finding 11: the posted buy leg pays its own setup fee ---------------------

    [Fact]
    public async Task EnchantPostedBuyLegChargesItsOwnSetupFee()
    {
        var data = await LoadCraftCatalogAsync();
        var prices = new Dictionary<string, long>
        {
            ["T4_2H_BOW"] = 1000, ["T4_2H_BOW@1"] = 6000, ["T4_RUNE"] = 10
        };
        var instantBuy = EnchantCalculator.CalculateStep("T4_2H_BOW", "T4_2H_BOW@1", prices, data, false,
            options: EnchantTradeOptions.Default);
        var postedBuy = EnchantCalculator.CalculateStep("T4_2H_BOW", "T4_2H_BOW@1", prices, data, false,
            options: new EnchantTradeOptions(MarketChannel.Order, MarketChannel.Instant));

        // Before: no buy fee -> 6000 - 480 tax - 1000 base - 3840 runes = 680.
        // After: ceil((1000 + 3840) × 2.5%) = 121 -> 559.
        Assert.Equal(680, instantBuy.Profit);
        Assert.Equal(559, postedBuy.Profit);
        Assert.Equal(121, instantBuy.Profit - postedBuy.Profit);

        // The chain charges the same fee on the whole input spend (base + all resources).
        var allPrices = new Dictionary<string, long>(prices)
        {
            ["T4_2H_BOW@2"] = 12000, ["T4_2H_BOW@3"] = 20000,
            ["T4_SOUL"] = 20, ["T4_RELIC"] = 30
        };
        var chainInstant = EnchantCalculator.CalculateChain("T4_2H_BOW", allPrices, data, false);
        var chainPosted = EnchantCalculator.CalculateChain("T4_2H_BOW", allPrices, data, false,
            options: new EnchantTradeOptions(MarketChannel.Order, MarketChannel.Instant));
        // Input spend = 1000 + 384×10 + 384×20 + 0×30 = 12,520; ceil(×2.5%) = 313.
        Assert.Equal(313, chainInstant.TotalProfit - chainPosted.TotalProfit);
    }

    // --- Finding 12: a posted buy leg pays a setup fee -----------------------------

    [Fact]
    public void PostedBuyLegPaysSetupFeeInCostAndRejectCheck()
    {
        var input = new FlipInput
        {
            ItemId = ItemId, BuyCity = "Bridgewatch", SellCity = "Black Market",
            BuyPrice = 1000, SellPrice = 1200,
            BuyPriceAt = Now, SellPriceAt = Now,
            Filters = new FlipFilterOptions { MaxPriceAge = TimeSpan.Zero, MinVolume7d = 0, TrollMultiple = 1 }
        };
        var instant = FlipCalculator.Calculate(input, Now);
        var posted = FlipCalculator.Calculate(input with { BuyChannel = MarketChannel.Order }, Now);

        // Before: the buy leg was never charged -> 1200 - 96 tax - 1000 = 104 net.
        // After: ceil(1000 × 2.5%) = 25 -> 79 net.
        Assert.Equal(0, instant.BuySetupFee);
        Assert.Equal(25, posted.BuySetupFee);
        Assert.Equal(104, instant.NetProfit);
        Assert.Equal(79, posted.NetProfit);

        // A marginal flip is rejected once the buy fee joins the cost basis.
        var marginal = input with { SellPrice = 1096 };
        Assert.True(FlipCalculator.Calculate(marginal, Now).IsAllowed); // 1096 - 88 - 1000 = 8
        Assert.Equal("No net profit",
            FlipCalculator.Calculate(marginal with { BuyChannel = MarketChannel.Order }, Now).RejectReason);

        // The scanner forwards the chosen buy channel to the calculator.
        var scanner = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Calc/FlipScanner.cs"));
        Assert.Contains("BuyChannel = effective.Buy", scanner);
    }

    // --- Finding 9: stability replay separates buy and sell setup rates -----------

    [Fact]
    public void StabilityReplaySeparatesBuyAndSellSetupRates()
    {
        var vm = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/ViewModels/FlipperViewModel.cs"));
        Assert.DoesNotContain("(1d - taxRate) * (1d - FlipCalculator.SetupFeeRate)", vm);
        Assert.DoesNotContain("var effectiveRate = taxRate + setupRate;", vm);
        Assert.Contains("var buySetupRate = ChannelPricing.SetupFeeRate(channels.Buy);", vm);
        Assert.Contains("var sellSetupRate = ChannelPricing.SetupFeeRate(sellChannel);", vm);
        Assert.Contains("buySetupRate: buySetupRate, sellSetupRate: sellSetupRate", vm);

        // The posted BUY setup belongs on the buy leg, not the sell value. With an
        // Order buy and an Instant sell, a sell of 111.5 against a buy of 100 clears
        // under 0.92*sell - 100*(1+0.025) = 0.08, but fails under the old folded
        // sell-side rate 0.895*sell - 100 = -0.2075.
        const double tax = 0.08;
        const double setup = FlipCalculator.SetupFeeRate;
        var history = Enumerable.Range(0, 5)
            .Select(i => new PriceDay(Now.AddDays(-i), 100, 111.5))
            .ToArray();
        var replay = StabilityReplay.Replay(100, 111.5, tax, history,
            buySetupRate: setup, sellSetupRate: 0);
        Assert.Equal(5, replay.Days);
        Assert.Equal(5, replay.ProfitableDays);
        Assert.Equal(1d, replay.HitRate, 6);
        Assert.True(0.92 * 111.5 - 100 * (1 + setup) > 0);
        Assert.True(0.895 * 111.5 - 100 < 0);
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

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found from " + AppContext.BaseDirectory);
            return dir.FullName;
        }
    }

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
