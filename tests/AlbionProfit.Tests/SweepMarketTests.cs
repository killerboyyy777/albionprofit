using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Regression coverage for the sweep-market audit findings 2, 7 and 8: the Black
/// Market scanner must charge a posted buy leg its setup fee, the sniper must round
/// each fee up on the gross bid, and a flip opportunity must expose its sell city as
/// the matchable Target while keeping the route as a display label.
/// </summary>
public sealed class SweepMarketTests
{
    private const string ItemId = "T4_CLOTH";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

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

    [Fact]
    public async Task Finding2_BlackMarketPostedBuyLegPaysItsOwnSetupFee()
    {
        var (store, client, catalog, time, root) = await SetupAsync();
        try
        {
            var filters = new FlipFilterOptions
            {
                MinVolume7d = 0, MaxPriceAge = TimeSpan.Zero, TrollMultiple = 1
            };
            var channels = new MarketChannelPair(MarketChannel.Order, MarketChannel.Instant);
            var scanner = new BlackMarketScanner(store, client, catalog, time);
            var results = await scanner.ScanAsync("europe", [ItemId], new AccountSettings(),
                new CharacterProfile(), TimeSpan.FromHours(1), TimeSpan.FromMinutes(10),
                filters, channels: channels);

            var row = Assert.Single(results, result => result.Quality == 1);
            Assert.Equal(1000, row.BuyPrice);   // posted buy reads the Caerleon bid
            Assert.Equal(2000, row.SellPrice);  // instant sell fills the BM bid
            Assert.Equal(160, row.Tax);         // ceil(2000 * 0.08)
            Assert.Equal(0, row.SetupFee);      // instant sell pays no setup fee
            Assert.Equal(ExitGesture.FillBuyOrder, row.Gesture); // sell side unchanged
            Assert.Equal(25, row.BuySetupFee);  // ceil(1000 * 0.025) - the fix
            Assert.Equal(815, row.NetProfit);   // 2000 - 1000 - 160 - 25

            // Same legs without the posted-buy charge reproduce the old, too-high BM net.
            var input = new FlipInput
            {
                ItemId = ItemId, BuyCity = "Caerleon", SellCity = "Black Market", Quality = 1,
                BuyPrice = 1000, SellPrice = 2000, BuyPriceAt = Now, SellPriceAt = Now,
                TaxRate = 0.08, Gesture = ExitGesture.FillBuyOrder,
                TimePerAction = TimeSpan.FromHours(1), Filters = filters
            };
            var withoutFee = FlipCalculator.Calculate(input, Now);
            Assert.Equal(0, withoutFee.BuySetupFee);
            Assert.Equal(840, withoutFee.NetProfit); // before: no 2.5% buy charge
            var withFee = FlipCalculator.Calculate(input with { BuyChannel = MarketChannel.Order }, Now);
            Assert.Equal(25, withFee.BuySetupFee);
            Assert.Equal(815, withFee.NetProfit);    // after: Flipper's number
            Assert.Equal(withFee.NetProfit, row.NetProfit);
            Assert.Equal(withFee.BuySetupFee, row.BuySetupFee);

            var source = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Calc/BlackMarketScanner.cs"));
            Assert.Contains("BuyChannel = effective.Buy", source);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Finding7_SniperMarginRoundsEachFeeUpOnGross()
    {
        var order = new LiveOrder(ItemId, "Bridgewatch", 1, 500, 2, 500, Now, "Alice");

        var row = SniperCalculator.Evaluate(order, 1000, 1001, false,
            ExitGesture.FillBuyOrder, now: Now);
        // tax = ceil(1001 * 0.08) = 81; an instant fill pays no setup fee.
        // Old fractional math: 1001 * 0.92 - 500 = 420.92. New: 1001 - 81 - 0 - 500 = 420.
        Assert.Equal(420, row.Margin, 6);
        Assert.Equal(420.92, 1001 * (1d - 0.08) - 500, 2); // documents the before number
        Assert.True(row.IsDeal);

        // A posted sell also pays ceil(1001 * 0.025) = ceil(25.025) = 26 setup.
        var posted = SniperCalculator.Evaluate(order, 1000, 1001, false,
            ExitGesture.PostSellOrder, now: Now);
        Assert.Equal(394, posted.Margin, 6); // 1001 - 81 - 26 - 500

        // Negative-infinity/no-price behaviour is preserved (the row reports 0).
        var missing = SniperCalculator.Evaluate(order with { Price = 0 }, 1000, 0, false,
            ExitGesture.FillBuyOrder, now: Now);
        Assert.Equal(0, missing.Margin, 6);
        Assert.False(missing.IsDeal);
    }

    [Fact]
    public void Finding8_FlipperOpportunityMatchesSellCityWatchRules()
    {
        // The shape the collector now emits for a Bridgewatch -> Black Market flip:
        // Target is the real sell city; the route text lives in a separate label.
        var flip = new Opportunity("Flipper", "city-flip", ItemId, "Black Market", 815, 40, 800,
            1, 2, Now, 0.85, RequiredSilver: 1000, Origin: "Bridgewatch",
            TargetLabel: "Bridgewatch → Black Market");

        Assert.Equal("Black Market", flip.Target);
        Assert.Equal("Bridgewatch", flip.Origin);
        Assert.Equal("Bridgewatch → Black Market", flip.TargetLabel);

        // Both endpoint cities raise a watch; an unrelated city does not.
        Assert.True(WatchRuleMatcher.Matches(
            new WatchRule("Alice", ItemId, 1, "Black Market", 0, 0), flip));
        Assert.True(WatchRuleMatcher.Matches(
            new WatchRule("Alice", ItemId, 1, "Bridgewatch", 0, 0), flip));
        Assert.False(WatchRuleMatcher.Matches(
            new WatchRule("Alice", ItemId, 1, "Caerleon", 0, 0), flip));

        // Before the fix Target held the route string, so a "Black Market" rule was false.
        var oldShape = flip with { Target = "Bridgewatch → Black Market" };
        Assert.False(WatchRuleMatcher.Matches(
            new WatchRule("Alice", ItemId, 1, "Black Market", 0, 0), oldShape));

        var collector = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Calc/OpportunityCollector.cs"));
        Assert.Contains("flip.ItemId, flip.SellCity, flip.NetProfit", collector);
        Assert.Contains("targetLabel: flip.Route", collector);
    }

    private static async Task<(MarketStore Store, AodpClient Client, ItemCatalog Catalog,
        FakeTimeSource Time, string Root)> SetupAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-sweep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        await File.WriteAllTextAsync(Path.Combine(root, "data", DatasetNames.Items),
            """[{"UniqueName":"T4_CLOTH","LocalizedNames":{"EN-US":"Cloth"}}]""");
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
        var catalog = await ItemCatalog.LoadAsync(new DatasetRepository(
            new HttpClient(new StubHttpHandler("[]")), options));
        var time = new FakeTimeSource(Now);
        // The store cleans quotes against its own clock: inject the same fake time so
        // the Dec 18 quotes are not treated as stale by a real Dec 21 system clock.
        var store = new MarketStore(":memory:", time);
        var client = new AodpClient(new HttpClient(new StubHttpHandler("[]")), store,
            new AodpRateLimiter(time), time);

        await store.SetNormalsAsync("europe", Enumerable.Range(1, 5)
            .Select(q => new MarketNormal("europe", ItemId, q, 1000, 0, Now)));
        // Fresh snapshot quotes on both legs for every quality so the scanner never
        // reaches the orderbook: a posted buy reads the Caerleon bid (1000), an
        // instant sell reads the Black Market bid (2000). Both stay under their caps.
        var quotes = Enumerable.Range(1, 5).SelectMany(q => new[]
        {
            new MarketQuote("europe", ItemId, "Caerleon", q, 1000, Now, 1000, Now,
                Now, QuoteSource.Rest, (Now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds()),
            new MarketQuote("europe", ItemId, "Black Market", q, 2000, Now, 2000, Now,
                Now, QuoteSource.Rest, (Now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds())
        });
        await store.UpsertQuotesAsync(quotes);
        return (store, client, catalog, time, root);
    }
}
