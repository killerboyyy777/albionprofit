using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Regression coverage for the opportunity-consistency audit findings: the optimizer
/// must price, fee and label an opportunity exactly as the module tab that shows it.
/// </summary>
public sealed class OpportunityConsistencyTests
{
    private static IReadOnlyDictionary<string, long> Prices(params (string Id, long Price)[] items) =>
        items.ToDictionary(item => item.Id, item => item.Price, StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, double> Weights(params (string Id, double Kg)[] items) =>
        items.ToDictionary(item => item.Id, item => item.Kg, StringComparer.Ordinal);

    [Fact]
    public void Finding2_CraftPricesUseSelectedCitiesAndChannels()
    {
        var materials = new[] { "T4_CLOTH", "T4_LEATHER" };
        var buyAsks = Prices(("T4_CLOTH", 100), ("T4_LEATHER", 50));
        var buyBids = Prices(("T4_CLOTH", 80), ("T4_LEATHER", 40));
        var sellAsks = Prices(("T5_BAG", 200));
        var sellBids = Prices(("T5_BAG", 180));
        var bmBids = Prices(("T5_BAG", 190));
        // What the old LoadAsync(city: null) call saw: the minimum ask across ALL cities.
        var globalAskMinimum = Prices(("T4_CLOTH", 60), ("T5_BAG", 60));

        var posted = OpportunityCollector.PriceCraft(materials, "T5_BAG", buyAsks, buyBids,
            sellAsks, sellBids, bmBids, new MarketChannelPair(MarketChannel.Order, MarketChannel.Order));
        var instant = OpportunityCollector.PriceCraft(materials, "T5_BAG", buyAsks, buyBids,
            sellAsks, sellBids, bmBids, new MarketChannelPair(MarketChannel.Instant, MarketChannel.Instant));

        // Before: cloth 60 (global ask min) and exit 60 (same global ask) for every
        // channel. After: posted legs price at 80 buy bid / 200 sell ask; instant legs
        // price at 100 buy ask / 180 sell bid. The Black Market exit stays a bid.
        Assert.Equal(60, globalAskMinimum["T4_CLOTH"]);
        Assert.Equal(80, posted.Materials["T4_CLOTH"]);
        Assert.Equal(40, posted.Materials["T4_LEATHER"]);
        Assert.Equal(200, posted.Exit);
        Assert.Equal(190, posted.Bm);
        Assert.Equal(100, instant.Materials["T4_CLOTH"]);
        Assert.Equal(50, instant.Materials["T4_LEATHER"]);
        Assert.Equal(180, instant.Exit);
        Assert.Equal(190, instant.Bm);
        Assert.NotEqual(globalAskMinimum["T4_CLOTH"], posted.Materials["T4_CLOTH"]);
    }

    [Fact]
    public void Finding3_BestChannelUsesAdditiveFeesAndConfiguredSellChannel()
    {
        // The old optimizer always charged the setup fee and used a multiplicative
        // rate; the Crafting tab charges setup only for a posted sell and rounds each
        // fee up once on gross. At 1,000,000 / 4% tax a posted city sell nets 935,000;
        // an instant fill pays no setup and nets 960,000.
        var posted = BestChannel.Pick(0, 0, 1_000_000, 0.04, MarketChannel.Order);
        var instant = BestChannel.Pick(0, 0, 1_000_000, 0.04, MarketChannel.Instant);
        Assert.Equal("Best city", posted.Name);
        Assert.Equal(935_000, posted.NetProfit, 6);
        Assert.Equal("Best city", instant.Name);
        Assert.Equal(960_000, instant.NetProfit, 6);

        // Rounding: 1,000,001 - ceil(40,000.04) - ceil(25,000.025) = 934,999,
        // whereas the old 1,000,001 * (1 - 0.04 - 0.025) gave 935,000.94.
        var rounded = BestChannel.Pick(0, 0, 1_000_001, 0.04, MarketChannel.Order);
        Assert.Equal(934_999, rounded.NetProfit, 6);

        // Black Market is always an instant fill: sales tax only, no setup fee.
        var bm = BestChannel.Pick(0, 1_000_000, 0, 0.04);
        Assert.Equal("Black Market", bm.Name);
        Assert.Equal(960_000, bm.NetProfit, 6);
    }

    [Fact]
    public void Finding4_TransportUsesDatasetWeightAndReportsRequiredKg()
    {
        // The shipped journal-items.json weights; the collector passes the T5_BAG
        // value through ItemWeights.KgPerUnit instead of hard-coding 1 kg.
        ItemWeights.Configure(Weights(("T5_BAG", 5.1), ("T4_CLOTH", 0.51), ("T8_CLOTH", 2.56)));
        try
        {
            var kg = ItemWeights.KgPerUnit("T5_BAG");
            Assert.Equal(5.1, kg, 6);
            var profile = new CharacterProfile { CarryWeight = 400, Budget = 10_000_000 };

            var result = OpportunityCollector.EvaluateTransport("T5_BAG", 10_000, 20_000, profile, false, kg);
            // 400 kg / 5.10 kg = 78 units, net 655,200 - the Transport tab's figures.
            Assert.Equal(78, result.Quantity);
            Assert.Equal(78 * 5.1, result.RequiredWeight, 6);
            Assert.Equal(655_200, result.NetProfit, 6);

            // Before: the optimizer's hard-coded 1 kg/unit gave 400 units and 3,360,000.
            var old = OpportunityCollector.EvaluateTransport("T5_BAG", 10_000, 20_000, profile, false, 1);
            Assert.Equal(400, old.Quantity);
            Assert.Equal(3_360_000, old.NetProfit, 6);
        }
        finally
        {
            ItemWeights.Configure(null);
        }
    }

    [Fact]
    public void Finding6_ActualProfitBasisLabelsItsThreeMeanings()
    {
        var trades = new ActualBasis(1_000, 1_500, 1, 1);

        var flip = ActualProfitBasis.Trades(trades);
        Assert.NotNull(flip);
        Assert.Equal(500, flip.Profit, 6);
        Assert.Equal("Actual sell - actual buy", flip.Basis);

        var craft = ActualProfitBasis.Craft(trades, 900);
        Assert.NotNull(craft);
        Assert.Equal(600, craft.Profit, 6);
        Assert.Equal("Actual sell / estimated cost", craft.Basis);

        var buyOnly = new ActualBasis(1_000, null, 1, 0);
        var haul = ActualProfitBasis.Haul(buyOnly, 2_000, 10, MarketChannel.Instant, MarketChannel.Instant, 0.08);
        Assert.NotNull(haul);
        // 10 x 2,000 - ceil(1,600 tax) - 10 x 1,000 actual buy = 8,400.
        Assert.Equal(8_400, haul.Profit, 6);
        Assert.Equal("Fee-net actual buy / estimated sell", haul.Basis);

        // Posted legs pay the 2.5% setup on their own gross, each rounded up once.
        var postedHaul = ActualProfitBasis.Haul(buyOnly, 2_000, 10, MarketChannel.Order, MarketChannel.Order, 0.08);
        Assert.NotNull(postedHaul);
        Assert.Equal(7_650, postedHaul.Profit, 6);
        Assert.Equal("Fee-net actual buy / estimated sell", postedHaul.Basis);
        Assert.Null(ActualProfitBasis.Haul(new ActualBasis(null, 1_500, 0, 1), 2_000, 10,
            MarketChannel.Instant, MarketChannel.Instant, 0.08));
    }

    [Fact]
    public void Finding10_IslandOffspringAreValuedAtSellSideBid()
    {
        const string id = "T3_FARM_CHICKEN_BABY";
        var prices = Prices((id, 100), ("T3_FARM_CHICKEN_GROWN", 500), ("T3_EGG", 100), ("T3_MEAT", 200));
        var sellBids = Prices((id, 70));
        var input = OpportunityCollector.IslandInputFor(id, new CharacterProfile(), new AccountSettings(),
            prices, sellBids);

        Assert.Equal(70, input.SellPrices![id]);
        var result = IslandCalculator.Calculate(input);
        Assert.True(result.OffspringYield > 0);
        Assert.Equal(result.OffspringYield * 70, result.OffspringRevenue, 6);

        // Passing the ask dictionary as SellPrices (the old bug) still over-valued them.
        var old = IslandCalculator.Calculate(input with { SellPrices = prices });
        Assert.Equal(result.OffspringYield * 100, old.OffspringRevenue, 6);
        Assert.True(old.OffspringRevenue > result.OffspringRevenue);
    }

    [Fact]
    public void Finding17_MaxBuyComparesPerUnitPriceNotTotalCapital()
    {
        var now = DateTimeOffset.UtcNow;
        var craft = new Opportunity("Crafting", "craft", "T4_CLOTH", "Black Market", 5_000, 20, 100,
            1, 1, now, 1, RequiredSilver: 1_000_000,
            RequiredMaterialQuantities: Prices(("T4_CLOTH", 100)));
        Assert.Equal(10_000, ActualProfitBasis.PerUnitBuyPrice(craft), 6);
        // Old code compared 1,000,000 capital with the threshold and rejected both.
        Assert.True(WatchRuleMatcher.Matches(new WatchRule("A", "T4_CLOTH", 1, "", 20_000, 0), craft));
        Assert.False(WatchRuleMatcher.Matches(new WatchRule("A", "T4_CLOTH", 1, "", 5_000, 0), craft));

        // T4_CLOTH is 0.51 kg in the dataset and in the tier fallback, so this
        // division is stable whether or not the data file was copied to test output.
        var haul = new Opportunity("Transport", "haul", "T4_CLOTH", "Black Market", 5_000, 20, 100,
            1, 1, now, 1, RequiredSilver: 780_000, RequiredWeight: 78 * 0.51);
        Assert.Equal(10_000, ActualProfitBasis.PerUnitBuyPrice(haul), 6);

        // A flip already carries a unit price in RequiredSilver; that stays unchanged.
        var flip = new Opportunity("Flipper", "city-flip", "T4_CLOTH", "Black Market", 5_000, 20, 100,
            1, 1, now, 1, RequiredSilver: 1_000, Origin: "Bridgewatch");
        Assert.True(WatchRuleMatcher.Matches(
            new WatchRule("A", "T4_CLOTH", 1, "Bridgewatch", 1_500, 0), flip));
        Assert.False(WatchRuleMatcher.Matches(
            new WatchRule("A", "T4_CLOTH", 1, "Bridgewatch", 500, 0), flip));
    }

    [Fact]
    public void Finding18_IslandInputsComeFromProfileAndTradePreferences()
    {
        var account = new AccountSettings();
        var profile = new CharacterProfile
        {
            City = "Lymhurst",
            IslandSize = 2,
            FocusPool = 15_000,
            SpecLevels = new Dictionary<string, int>(StringComparer.Ordinal) { ["island"] = 100 },
            CalculatorCities = new Dictionary<string, CityPair>(StringComparer.Ordinal)
            {
                ["Island"] = new CityPair("Lymhurst", "Lymhurst")
            },
            CalculatorChannels = new Dictionary<string, MarketChannelPair>(StringComparer.Ordinal)
            {
                ["Island"] = new MarketChannelPair(MarketChannel.Instant, MarketChannel.Order)
            }
        };
        var prices = Prices(("T3_FARM_CHICKEN_BABY", 100));
        var bids = Prices(("T3_FARM_CHICKEN_BABY", 70));

        var input = OpportunityCollector.IslandInputFor("T3_FARM_CHICKEN_BABY", profile, account, prices, bids);
        Assert.Equal("Lymhurst", input.City);
        Assert.Equal("Lymhurst", input.IslandCity);
        Assert.Equal(2, input.Plots);
        Assert.Equal(15_000, input.FocusPool);
        Assert.Equal(100, input.FarmingSpec);
        Assert.Equal(MarketChannel.Instant, input.BuyChannel);
        Assert.Equal(MarketChannel.Order, input.SellChannel);
        Assert.True(input.PostSell);

        // Unset values fall back to the Island tab's defaults: Bridgewatch, one plot,
        // 30,000 focus, no spec and an instant (not a posted) sell.
        var blank = OpportunityCollector.IslandInputFor("T3_FARM_CHICKEN_BABY",
            new CharacterProfile(), account, prices, bids);
        Assert.Equal("Bridgewatch", blank.City);
        Assert.Equal(1, blank.Plots);
        Assert.Equal(30_000, blank.FocusPool);
        Assert.Equal(0, blank.FarmingSpec);
        Assert.False(blank.PostSell);
    }
}
