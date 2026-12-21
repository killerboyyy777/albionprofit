using System.Text.RegularExpressions;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Batch-4 opportunity-consistency findings: the optimizer must use the same route,
/// price legs and tax rule as the tab that shows each opportunity.
/// </summary>
public sealed class Batch4CollectorTests
{
    private static IReadOnlyDictionary<string, long> D(params (string Id, long Price)[] items) =>
        items.ToDictionary(item => item.Id, item => item.Price, StringComparer.Ordinal);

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

    private static string Compact(string source) => Regex.Replace(source, @"\s+", " ");

    [Fact]
    public void Finding1_TransportUsesProfileBuyCityChannelsTripTimeAndRisk()
    {
        var profile = new CharacterProfile
        {
            City = "Lymhurst",
            CarryWeight = 1000,
            Budget = 100_000_000,
            CalculatorCities = new Dictionary<string, CityPair>(StringComparer.Ordinal)
            {
                ["Transport"] = new CityPair("Lymhurst", "Black Market")
            },
            CalculatorChannels = new Dictionary<string, MarketChannelPair>(StringComparer.Ordinal)
            {
                ["Transport"] = new MarketChannelPair(MarketChannel.Order, MarketChannel.Instant)
            }
        };
        var channels = new MarketChannelPair(MarketChannel.Order, MarketChannel.Instant);

        var result = OpportunityCollector.EvaluateTransport("T5_BAG", 10_000, 20_000, profile, false, 1,
            "Lymhurst", "Black Market", channels, TimeSpan.FromHours(2), 3, 0.08);

        Assert.Equal("Lymhurst", result.From);
        Assert.Equal("Black Market", result.To);
        Assert.Equal(MarketChannel.Order, result.BuyChannel);
        Assert.Equal(MarketChannel.Instant, result.SellChannel);
        Assert.True(result.BuySetupFee > 0); // a posted buy leg pays its own 2.5% fee
        Assert.Equal(3, result.RiskWeight);
        Assert.Equal(result.NetProfit / 2d, result.SilverPerHour, 6);

        // Even the compatibility overload now follows the character's buy city/channels
        // instead of a hard-coded Bridgewatch/Instant route.
        var legacy = OpportunityCollector.EvaluateTransport("T5_BAG", 10_000, 20_000, profile, false, 1);
        Assert.Equal("Lymhurst", legacy.From);
        Assert.Equal(MarketChannel.Order, legacy.BuyChannel);

        var collector = Compact(Source("Calc", "OpportunityCollector.cs"));
        Assert.Contains("TradePreferences.Cities(profile, \"Transport\")", collector);
        Assert.Contains("TradePreferences.Channels(profile, account, \"Transport\")", collector);
    }

    [Fact]
    public void Finding2_IslandOutputsUseSellLegAndEarthwormFlagsFlowThrough()
    {
        const string baby = "T3_FARM_CHICKEN_BABY";
        const string grown = "T3_FARM_CHICKEN_GROWN";
        const string egg = "T3_EGG";
        const string meat = "T3_MEAT";
        const string wheatSeed = "T3_FARM_WHEAT_SEED";
        const string wheat = "T3_WHEAT";
        var worm = IslandCatalog.EarthwormItemId;
        var inputs = new[] { baby, wheatSeed };
        var outputs = new[] { grown, egg, meat, wheat, worm };

        var buyAsks = D((baby, 1000), (wheatSeed, 100), (grown, 900_000), (egg, 900_000),
            (meat, 900_000), (wheat, 900_000), (worm, 0));
        var buyBids = D((baby, 800), (wheatSeed, 80), (grown, 800_000), (egg, 800_000),
            (meat, 800_000), (wheat, 800_000), (worm, 0));
        var sellAsks = D((baby, 800), (wheatSeed, 80), (grown, 5000), (egg, 3000),
            (meat, 2200), (wheat, 600), (worm, 0));
        var sellBids = D((baby, 700), (wheatSeed, 70), (grown, 4000), (egg, 2500),
            (meat, 1800), (wheat, 500), (worm, 0));

        var legs = OpportunityCollector.PriceIslandLegs(buyAsks, buyBids, sellAsks, sellBids,
            inputs, outputs, MarketChannelPair.Default);

        // Inputs take the buy ask; every output takes the sell bid, never the buy ask.
        Assert.Equal(1000, legs.Prices[baby]);
        Assert.Equal(100, legs.Prices[wheatSeed]);
        Assert.Equal(700, legs.SellPrices[baby]);
        Assert.Equal(4000, legs.Prices[grown]);
        Assert.Equal(2500, legs.Prices[egg]);
        Assert.Equal(1800, legs.Prices[meat]);
        // Earthworm's missing quote is seeded with the tab's Europe default.
        Assert.Equal(IslandCatalog.EarthwormPriceDefaultEurope, legs.Prices[worm]);
        Assert.Equal(IslandCatalog.EarthwormPriceDefaultEurope, legs.SellPrices[worm]);

        // A real worm quote keeps the sell leg instead of falling back to the default.
        var quoted = OpportunityCollector.PriceIslandLegs(buyAsks, buyBids, sellAsks,
            D((baby, 800), (wheatSeed, 80), (grown, 5000), (egg, 3000), (meat, 2200),
                (wheat, 600), (worm, 650)), inputs, outputs, MarketChannelPair.Default);
        Assert.Equal(650, quoted.Prices[worm]);
        Assert.Equal(650, quoted.SellPrices[worm]);

        // Premium now resolves per character first, falling back to the account when
        // ProfileState is not loaded (the headless test host), so set the account flag.
        var profile = new CharacterProfile { Name = "Alice", Premium = true };
        var account = new AccountSettings { Premium = true };
        var input = OpportunityCollector.IslandInputFor(baby, profile, account,
            legs.Prices, legs.SellPrices, premiumDoublesEarthworms: true);

        Assert.True(input.PremiumDoublesEarthworms);
        Assert.Equal(legs.SellPrices, input.SellPrices);

        var pasture = IslandCalculator.Calculate(input);
        Assert.True(pasture.OffspringYield > 0);
        Assert.True(pasture.MeatYield > 0);
        Assert.True(pasture.AnimalProductYield > 0);
        Assert.Equal(4000, pasture.OutputPrice); // grown animal at the SELL price
        Assert.Equal(pasture.OffspringYield * 700, pasture.OffspringRevenue, 6);
        Assert.Equal(pasture.AnimalProductYield * 2500, pasture.AnimalProductRevenue, 6);
        Assert.Equal(pasture.MeatYield * 1800, pasture.MeatRevenue, 6);

        var crop = OpportunityCollector.IslandInputFor(wheatSeed, profile, account,
            legs.Prices, legs.SellPrices, premiumDoublesEarthworms: true);
        var cropResult = IslandCalculator.Calculate(crop);
        var plainCrop = IslandCalculator.Calculate(
            OpportunityCollector.IslandInputFor(wheatSeed, profile, account, legs.Prices, legs.SellPrices));
        Assert.Equal(cropResult.ByproductYield * IslandCatalog.EarthwormPriceDefaultEurope,
            cropResult.ByproductRevenue, 6);
        Assert.Equal(IslandCatalog.EarthwormPerSeed * IslandCalculator.PlantsPerPlot * 2d,
            cropResult.ByproductYield, 6);
        Assert.Equal(cropResult.ByproductYield / 2d, plainCrop.ByproductYield, 6);
    }

    [Fact]
    public void Finding3_CraftBlackMarketExitIsAlwaysAnInstantBid()
    {
        var vm = Compact(Source("ViewModels", "CraftViewModel.cs"));
        Assert.Contains("CraftingCalculator.BlackMarketCity, MarketChannel.Instant, false", vm);
        Assert.DoesNotContain("BlackMarketCity, channels.Sell, false", vm);

        // A posted sell reads the BM ask (normally 0), which erased the margin; the
        // standing buy order is the only real exit the Black Market offers.
        Assert.Equal(500, ChannelPricing.PriceFor(MarketChannel.Instant, false, 0, 500));
        Assert.Equal(0, ChannelPricing.PriceFor(MarketChannel.Order, false, 0, 500));
    }

    [Fact]
    public void Finding4_AllTaxRatesResolveThroughTaxResolver()
    {
        Assert.Equal(0.04, TaxResolver.RateFor(false, 0.02), 6); // clamped into the band
        Assert.Equal(0.06, TaxResolver.RateFor(false, 0.06), 6);
        Assert.Equal(0.08, TaxResolver.RateFor(false, 0.10), 6);
        Assert.Equal(0.04, TaxResolver.RateFor(true, 0.06), 6); // Premium cap
        Assert.Equal(0.04, TaxResolver.RateFor(true, 0.10), 6);
        Assert.Equal(TaxResolver.StandardRate, TaxResolver.RateFor(false, null), 6);

        var collector = Compact(Source("Calc", "OpportunityCollector.cs"));
        var transportVm = Compact(Source("ViewModels", "TransportViewModel.cs"));
        var craftVm = Compact(Source("ViewModels", "CraftViewModel.cs"));

        Assert.Contains("TaxResolver.RateFor(AppServices.Premium, account.DefaultTaxRate)", collector);
        Assert.Contains("TaxResolver.RateFor(AppServices.Premium, AppServices.Account.DefaultTaxRate)", transportVm);
        Assert.Contains("TaxResolver.RateFor(AppServices.Premium, AppServices.Account.DefaultTaxRate)", craftVm);
        Assert.DoesNotContain("Math.Min(account.DefaultTaxRate, 0.04)", collector);
        Assert.DoesNotContain("Math.Min(AppServices.Account.DefaultTaxRate, 0.04)", transportVm);
        Assert.DoesNotContain("Math.Min(AppServices.Account.DefaultTaxRate, 0.04)", craftVm);
    }
}
