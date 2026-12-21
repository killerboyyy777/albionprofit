using AlbionProfit.App.Calc;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Wiki-sourced island corrections: earthworm byproduct, produce/focus/seed-return math,
/// animal goods/meat/offspring, herb bonus cities, and channel/city trade legs.
/// </summary>
public sealed class WaveSourcedIslandTests
{
    private static readonly string[] FoodCrops =
    [
        "T1_FARM_CARROT_SEED", "T2_FARM_BEAN_SEED", "T3_FARM_WHEAT_SEED", "T4_FARM_TURNIP_SEED",
        "T5_FARM_CABBAGE_SEED", "T6_FARM_POTATO_SEED", "T7_FARM_CORN_SEED", "T8_FARM_PUMPKIN_SEED"
    ];

    private static readonly string[] Herbs =
    [
        "T2_FARM_AGARIC_SEED", "T3_FARM_COMFREY_SEED", "T4_FARM_BURDOCK_SEED", "T5_FARM_TEASEL_SEED",
        "T6_FARM_FOXGLOVE_SEED", "T7_FARM_MULLEIN_SEED", "T8_FARM_YARROW_SEED"
    ];

    private static readonly string[] RoyalCities =
        ["Lymhurst", "Bridgewatch", "Martlock", "Thetford", "Fort Sterling", "Caerleon"];

    private static IReadOnlyDictionary<string, long> Prices => new Dictionary<string, long>
    {
        ["T3_FARM_WHEAT_SEED"] = 100,
        ["T3_WHEAT"] = 200,
        ["T2_FARM_AGARIC_SEED"] = 300,
        ["T2_AGARIC"] = 600,
        ["T3_FARM_CHICKEN_BABY"] = 5000,
        ["T3_FARM_CHICKEN_GROWN"] = 7000,
        ["T8_FARM_COW_BABY"] = 30000,
        ["T8_FARM_COW_GROWN"] = 40000,
        ["T4_FARM_OX_BABY"] = 8000,
        ["T4_FARM_OX_GROWN"] = 10000,
        [IslandCatalog.EarthwormItemId] = IslandCatalog.EarthwormPriceDefaultEurope
    };

    private static IslandResult Run(string id, string city, bool premium = false, int spec = 0,
        bool premiumWorm = false, MarketChannel? sellChannel = null,
        IReadOnlyDictionary<string, long>? prices = null) =>
        IslandCalculator.Calculate(new IslandInput(id, city, false, spec, 1, 30_000, prices ?? Prices,
            IslandCity: city, Premium: premium, PostSell: false,
            SellChannel: sellChannel, PremiumDoublesEarthworms: premiumWorm));

    private static string NeutralCityFor(string id)
    {
        var activity = IslandCatalog.Find(id)!;
        return RoyalCities.First(city => !activity.BonusCities.Contains(city, StringComparer.OrdinalIgnoreCase));
    }

    // --- 1: earthworm byproduct ------------------------------------------------------------

    [Fact]
    public void EarthwormItemAndEuropeDefaultAreDocumented()
    {
        Assert.Equal("T1_WORM", IslandCatalog.EarthwormItemId);
        Assert.Equal(400, IslandCatalog.EarthwormPriceDefaultEurope);
        Assert.Equal(0.10, IslandCatalog.EarthwormPerSeed, 6);
    }

    [Fact]
    public void CropsAndHerbsYieldTenPercentEarthwormPerPlantedSeed()
    {
        var crop = Run("T3_FARM_WHEAT_SEED", "Martlock");
        Assert.Equal(IslandCatalog.EarthwormItemId, crop.ByproductId);
        Assert.Equal(IslandCalculator.PlantsPerPlot * 0.10, crop.ByproductYield, 6);
        Assert.Equal(0.9 * IslandCatalog.EarthwormPriceDefaultEurope, crop.ByproductRevenue, 6);

        var herb = Run("T2_FARM_AGARIC_SEED", "Thetford");
        Assert.Equal(IslandCatalog.EarthwormItemId, herb.ByproductId);
        Assert.Equal(0.9, herb.ByproductYield, 6);
    }

    [Fact]
    public void EarthwormRevenueIsBookedOnlyWhenItsPriceIsKnown()
    {
        var without = new Dictionary<string, long>(Prices);
        without.Remove(IslandCatalog.EarthwormItemId);
        var crop = Run("T3_FARM_WHEAT_SEED", "Martlock", prices: without);
        Assert.Equal(0.9, crop.ByproductYield, 6);
        Assert.Equal(0, crop.ByproductRevenue, 6);
    }

    [Fact]
    public void PremiumEarthwormDoublingIsOffByDefaultAndConfigurable()
    {
        var plain = Run("T3_FARM_WHEAT_SEED", "Martlock", premium: true);
        Assert.Equal(0.9, plain.ByproductYield, 6);

        var doubled = Run("T3_FARM_WHEAT_SEED", "Martlock", premium: true, premiumWorm: true);
        Assert.Equal(1.8, doubled.ByproductYield, 6);

        // The product yield still doubles on Premium independently of the worm toggle.
        Assert.Equal(plain.Yield, doubled.Yield, 6);
    }

    // --- 2: produce, focus and seed return -------------------------------------------------

    [Fact]
    public void ProduceUsesAverageYieldCityBonusAndPremiumWithoutSpecMultiplier()
    {
        Assert.Equal(3d, IslandCatalog.ProducePerSeedMin);
        Assert.Equal(6d, IslandCatalog.ProducePerSeedMax);
        Assert.Equal(4.5d, IslandCatalog.ProducePerSeedAverage);

        var neutral = Run("T3_FARM_WHEAT_SEED", "Caerleon");
        Assert.Equal(4.5 * IslandCalculator.PlantsPerPlot, neutral.Yield, 6);

        var boosted = Run("T3_FARM_WHEAT_SEED", "Martlock");
        Assert.Equal(4.5 * IslandCalculator.PlantsPerPlot * 1.10, boosted.Yield, 6);

        var premium = Run("T3_FARM_WHEAT_SEED", "Caerleon", premium: true);
        Assert.Equal(4.5 * IslandCalculator.PlantsPerPlot * 2, premium.Yield, 6);

        var highSpec = Run("T3_FARM_WHEAT_SEED", "Caerleon", spec: 100);
        Assert.Equal(neutral.Yield, highSpec.Yield, 6);
    }

    [Theory]
    [InlineData(0, 1000d)]
    [InlineData(50, 562.5d)]
    [InlineData(100, 125d)]
    [InlineData(-10, 1000d)]
    [InlineData(500, 125d)]
    public void WateringFocusIs1000Minus875TimesSpecOver100(int spec, double expected)
    {
        Assert.Equal(expected, IslandCalculator.WaterFocusPerPlant(spec), 6);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(0.60)]
    [InlineData(1d)]
    [InlineData(1.40)]
    [InlineData(2d)]
    public void SeedReturnIsMinOnePlusTheExcessOverOne(double p)
    {
        Assert.Equal(p, IslandCatalog.ExpectedSeedReturn(p), 6);
    }

    [Theory]
    [InlineData("T1_FARM_CARROT_SEED", 2.00)]
    [InlineData("T2_FARM_BEAN_SEED", 1.67)]
    [InlineData("T3_FARM_WHEAT_SEED", 1.40)]
    [InlineData("T4_FARM_TURNIP_SEED", 1.27)]
    [InlineData("T5_FARM_CABBAGE_SEED", 1.20)]
    [InlineData("T6_FARM_POTATO_SEED", 1.13)]
    [InlineData("T7_FARM_CORN_SEED", 1.09)]
    [InlineData("T8_FARM_PUMPKIN_SEED", 1.07)]
    public void WateredCropTotalsMatchTheWikiTable(string id, double total)
    {
        var activity = IslandCatalog.Find(id)!;
        Assert.Equal(total, IslandCatalog.ExpectedSeedReturn(activity.SeedReturn + activity.WateredSeedBonus), 2);
    }

    // --- 3: animals ------------------------------------------------------------------------

    [Fact]
    public void AnimalProductsScaleFromNinePerTwentyTwoHoursToEighteenPerCycle()
    {
        // Before: a 44 h livestock cycle booked 9 products (9 per 44 h) - half the wiki rate.
        // After: 9 products per 22 h × (44 / 22) = 18 per cycle, +10% in the bonus city.
        var away = Run("T3_FARM_CHICKEN_BABY", NeutralCityFor("T3_FARM_CHICKEN_BABY"));
        Assert.Equal(18d, away.AnimalProductYield, 6);

        var home = Run("T3_FARM_CHICKEN_BABY", "Fort Sterling");
        Assert.Equal(18d * 1.10, home.AnimalProductYield, 6);
        Assert.Equal(9d, IslandCatalog.AnimalProductPerCycle); // still the per-22 h rate
        Assert.Equal(22d, IslandCatalog.AnimalProductHours);
    }

    [Fact]
    public void ButcheringYieldsEighteenMeatPerAnimal()
    {
        Assert.Equal(18d, IslandCatalog.MeatPerAnimal);
        var pasture = Run("T3_FARM_CHICKEN_BABY", "Fort Sterling");
        Assert.Equal(18d, pasture.MeatYield, 6);
    }

    [Theory]
    [InlineData("T3_FARM_CHICKEN_BABY", 1.40)]
    [InlineData("T4_FARM_GOAT_BABY", 1.2666)]
    [InlineData("T8_FARM_COW_BABY", 1.0666)]
    [InlineData("T4_FARM_OX_BABY", 1.0533)]
    public void OffspringUsesTheWikiTotalColumn(string id, double total)
    {
        Assert.Equal(total, IslandCatalog.Find(id)!.OffspringYield, 4);
        Assert.Equal(total, Run(id, NeutralCityFor(id)).OffspringYield, 4);
    }

    [Fact]
    public void PremiumHalvesGrowthAndDoublesPastureCyclesPerDay()
    {
        Assert.Equal(44d, IslandCatalog.AnimalGrowthHours);
        Assert.Equal(22d, IslandCatalog.PremiumAnimalGrowthHours);

        var plain = Run("T3_FARM_CHICKEN_BABY", "Fort Sterling");
        Assert.Equal(24d / IslandCatalog.AnimalGrowthHours, plain.CyclesPerDay, 6);

        var premium = Run("T3_FARM_CHICKEN_BABY", "Fort Sterling", premium: true);
        Assert.Equal(24d / IslandCatalog.PremiumAnimalGrowthHours, premium.CyclesPerDay, 6);
        Assert.Equal(2 * plain.CyclesPerDay, premium.CyclesPerDay, 6);
    }

    [Fact]
    public void T8CowUsesTheFixedFortyFourHourLivestockCycle()
    {
        var cow = IslandCatalog.Find("T8_FARM_COW_BABY")!;
        var horse = IslandCatalog.Find("T8_FARM_HORSE_BABY")!;

        // Before: livestock used the mount tier table -> cow 284 h, 24/284 cycles/day.
        // After: all farm animals grow in 44 h (22 h Premium) -> 24/44 cycles/day.
        Assert.Equal(44d, cow.CycleHours);
        Assert.Equal(24d / 44d, cow.CyclesPerDay, 6);
        Assert.Equal(24d / IslandCatalog.PremiumAnimalGrowthHours,
            Run("T8_FARM_COW_BABY", "Martlock", premium: true).CyclesPerDay, 6);

        // Mounts are the ONLY animals whose growth scales by tier: 44/92/140/188/236/284 h.
        Assert.Equal(284d, horse.CycleHours);
        Assert.Equal(24d / 284d, horse.CyclesPerDay, 6);
        Assert.Equal(284d, IslandCatalog.GrowthHoursFor(8));
        Assert.Equal(44d, IslandCatalog.GrowthHoursFor(3));
    }

    [Fact]
    public void AnimalProductAndMeatIdsAreInTheViewAndCollectorPriceUniverses()
    {
        var root = RepoRoot;
        var vm = File.ReadAllText(Path.Combine(root, "src/AlbionProfit.App/ViewModels/IslandViewModel.cs"));
        var collector = File.ReadAllText(Path.Combine(root, "src/AlbionProfit.App/Calc/OpportunityCollector.cs"));
        // Before: the price universe held only Id/OutputId/earthworm, so eggs/milk and
        // meat were never requested and their revenue was always zero in the app.
        Assert.Contains("activity.ProductItemId", vm);
        Assert.Contains("activity.MeatItemId", vm);
        Assert.Contains("activity.ProductItemId", collector);
        Assert.Contains("activity.MeatItemId", collector);
    }

    [Fact]
    public void EggsAndMeatRevenueIsBookedWhenTheirPricesAreProvided()
    {
        // Before (T3_EGG/T3_MEAT absent from prices): both revenues 0. After: priced.
        var without = Run("T3_FARM_CHICKEN_BABY", "Fort Sterling");
        Assert.Equal(0, without.AnimalProductRevenue);
        Assert.Equal(0, without.MeatRevenue);

        var withPrices = new Dictionary<string, long>(Prices)
        {
            ["T3_EGG"] = 100,
            ["T3_MEAT"] = 200
        };
        var result = Run("T3_FARM_CHICKEN_BABY", "Fort Sterling", prices: withPrices);
        // 18 products × 1.10 city bonus × 100 = 1,980 (old per-cycle model: 9.9 × 100 = 990).
        Assert.Equal(19.8 * 100, result.AnimalProductRevenue, 6);
        // 18 meat × 200 = 3,600.
        Assert.Equal(18 * 200, result.MeatRevenue, 6);
    }

    [Fact]
    public void OffspringArePricedOnTheSellLegNotTheBuyLeg()
    {
        var buyPrices = new Dictionary<string, long>(Prices); // baby = 5,000 on the buy leg
        var sellPrices = new Dictionary<string, long>(buyPrices)
        {
            ["T3_FARM_CHICKEN_BABY"] = 7_000 // same baby animal, sold on the sell leg
        };
        IslandResult RunWithSellLeg() => IslandCalculator.Calculate(new IslandInput(
            "T3_FARM_CHICKEN_BABY", "Fort Sterling", false, 0, 1, 30_000, buyPrices,
            IslandCity: "Fort Sterling", PostSell: false, SellPrices: sellPrices));

        // Before: offspring valued at the 5,000 buy price -> 1.4 × 5,000 = 7,000.
        Assert.Equal(1.40 * 5_000, Run("T3_FARM_CHICKEN_BABY", "Fort Sterling").OffspringRevenue, 6);
        // After: offspring valued at the 7,000 sell price -> 1.4 × 7,000 = 9,800.
        Assert.Equal(1.40 * 7_000, RunWithSellLeg().OffspringRevenue, 6);
    }

    // --- 4: herbs and bonus cities ---------------------------------------------------------

    [Fact]
    public void BrecilienBonusAppliesToCropsOnly()
    {
        foreach (var id in FoodCrops)
        {
            var away = Run(id, NeutralCityFor(id));
            var brecilien = Run(id, "Brecilien");
            Assert.Equal(away.Yield * 1.10, brecilien.Yield, 6);
        }

        foreach (var id in Herbs)
        {
            var away = Run(id, NeutralCityFor(id));
            var brecilien = Run(id, "Brecilien");
            Assert.Equal(away.Yield, brecilien.Yield, 6);
        }
    }

    [Fact]
    public void HerbsWithTwoBonusCitiesAreStoredAsLists()
    {
        Assert.Equal(new[] { "Bridgewatch", "Caerleon" }, IslandCatalog.Find("T5_FARM_TEASEL_SEED")!.BonusCities);
        Assert.Equal(new[] { "Caerleon", "Thetford" }, IslandCatalog.Find("T7_FARM_MULLEIN_SEED")!.BonusCities);
        Assert.Equal(new[] { "Thetford" }, IslandCatalog.Find("T2_FARM_AGARIC_SEED")!.BonusCities);

        var teaselAtCaerleon = Run("T5_FARM_TEASEL_SEED", "Caerleon");
        var teaselAtBridgewatch = Run("T5_FARM_TEASEL_SEED", "Bridgewatch");
        Assert.Equal(teaselAtBridgewatch.Yield, teaselAtCaerleon.Yield, 6);
    }

    // --- 5: channel and city trade legs ----------------------------------------------------

    [Fact]
    public void ChannelPricingPicksTheTradedSideAndOnlyPostsPayAFee()
    {
        Assert.Equal(100, ChannelPricing.PriceFor(MarketChannel.Instant, true, 100, 90));
        Assert.Equal(90, ChannelPricing.PriceFor(MarketChannel.Order, true, 100, 90));
        Assert.Equal(90, ChannelPricing.PriceFor(MarketChannel.Instant, false, 100, 90));
        Assert.Equal(100, ChannelPricing.PriceFor(MarketChannel.Order, false, 100, 90));
        Assert.Equal(0, ChannelPricing.SetupFeeRate(MarketChannel.Instant));
        Assert.Equal(FlipCalculator.SetupFeeRate, ChannelPricing.SetupFeeRate(MarketChannel.Order));
        Assert.Equal(MarketChannelPair.Default, new MarketChannelPair(MarketChannel.Instant, MarketChannel.Instant));
    }

    private static double NetProceeds(long gross, double setupRate)
    {
        var (tax, setup) = FlipCalculator.Fees(gross, 0.08, setupRate);
        return gross - tax - setup;
    }

    [Fact]
    public void CalculatorTakesSellFeeFromTheSuppliedChannel()
    {
        var instant = Run("T3_FARM_WHEAT_SEED", "Caerleon", sellChannel: MarketChannel.Instant);
        var posted = Run("T3_FARM_WHEAT_SEED", "Caerleon", sellChannel: MarketChannel.Order);

        var wormGross = (long)(0.9 * IslandCatalog.EarthwormPriceDefaultEurope);
        var seedCost = 9 * 100 * (1 - 0.60); // dry wheat keeps its 0.60 base seed return
        // The byproduct uses exact percentage tax, not a per-order ceiling.
        Assert.Equal(NetProceeds((long)(instant.Yield * 200), 0) - seedCost + wormGross * (1 - 0.08),
            instant.ProfitPerCycle, 6);
        Assert.Equal(NetProceeds((long)(posted.Yield * 200), FlipCalculator.SetupFeeRate)
                     - seedCost + wormGross * (1 - 0.08 - FlipCalculator.SetupFeeRate),
            posted.ProfitPerCycle, 6);
    }

    [Fact]
    public void ViewUsesSharedCityAndChannelPreferencesAndExposesPickers()
    {
        var root = RepoRoot;
        var vm = File.ReadAllText(Path.Combine(root, "src/AlbionProfit.App/ViewModels/IslandViewModel.cs"));
        Assert.Contains("TradePreferences.IslandCities", vm);
        Assert.Contains("TradePreferences.Channels", vm);
        Assert.Contains("ChannelPricing.PriceFor", vm);
        Assert.Contains("SellChannel: channels.Sell", vm);

        var xaml = File.ReadAllText(Path.Combine(root, "src/AlbionProfit.App/Views/IslandView.xaml"));
        Assert.Contains("SelectedItem=\"{Binding BuyCity}\"", xaml);
        Assert.Contains("SelectedItem=\"{Binding SellCity}\"", xaml);
        Assert.Contains("SelectedItem=\"{Binding BuyChannel}\"", xaml);
        Assert.Contains("SelectedItem=\"{Binding SellChannel}\"", xaml);
    }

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
}
