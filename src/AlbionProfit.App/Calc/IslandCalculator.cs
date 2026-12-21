namespace AlbionProfit.App.Calc;

public sealed record IslandInput(
    string ActivityId,
    string City,
    bool Watered,
    int FarmingSpec,
    int Plots,
    double FocusPool,
    IReadOnlyDictionary<string, long> Prices,
    string IslandCity = "Bridgewatch",
    string Pool = "here",
    bool FavouriteFeed = false,
    bool Premium = false,
    bool PostSell = true,
    MarketChannel? BuyChannel = null,
    MarketChannel? SellChannel = null,
    bool PremiumDoublesEarthworms = false)
{
    public bool BuyHere => Pool == "here" || Pool == "any";
}

public sealed record IslandResult(
    string ActivityId,
    string OutputId,
    bool IsPasture,
    double SeedCost,
    double FocusCost,
    double Yield,
    double OutputPrice,
    double ProfitPerCycle,
    double CyclesPerDay,
    double ProfitPerDay,
    double TotalIslandProfit,
    bool PricesKnown,
    bool FocusAvailable,
    string ByproductId = "",
    double ByproductYield = 0,
    double ByproductRevenue = 0,
    double AnimalProductYield = 0,
    double MeatYield = 0,
    double OffspringYield = 0);

/// <summary>Plot and pasture cycles: buy at the island city, sell there with tax and setup fee.</summary>
public static class IslandCalculator
{
    /// <summary>A farm or herb garden plot holds nine plants; a pasture holds one animal.</summary>
    public const int PlantsPerPlot = 9;

    /// <summary>Focus to water one plant with no farming specialization learned.</summary>
    public const double WaterFocusAtZeroSpec = 1000;

    /// <summary>Focus to water one plant at full farming specialization.</summary>
    public const double WaterFocusAtFullSpec = 125;

    /// <summary>Farming specialization level at which watering reaches its minimum focus cost.</summary>
    public const int FullFarmingSpec = 100;

    /// <summary>Brecilien's island bonus covers every crop plot, not herbs or pastures.</summary>
    public const string BrecilienCity = IslandCatalog.BrecilienCity;

    /// <summary>
    /// Watering focus per plant falls linearly from 1000 at spec 0 to 125 at full spec:
    /// 1000 - 875 * spec / FullFarmingSpec. The active spec is clamped to [0, 100], so a
    /// zero or out-of-range profile value cannot produce a negative or free watering cost.
    /// Endpoints are wiki-verified; the intermediate values are a linear interpolation estimate.
    /// </summary>
    public static double WaterFocusPerPlant(int farmingSpec)
    {
        var spec = Math.Clamp(farmingSpec, 0, FullFarmingSpec);
        return WaterFocusAtZeroSpec
               - (WaterFocusAtZeroSpec - WaterFocusAtFullSpec) * spec / FullFarmingSpec;
    }

    public static IslandResult Calculate(IslandInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var activity = IslandCatalog.Find(input.ActivityId);
        if (activity is null)
            return new IslandResult(input.ActivityId, "", false, 0, 0, 0, 0, 0, 0, 0, 0, false, true);

        var seedKnown = input.Prices.TryGetValue(activity.Id, out var seedPrice);
        var outputKnown = input.Prices.TryGetValue(activity.OutputId, out var outputPrice);
        var plots = Math.Max(0, input.Plots);
        var plants = activity.IsPasture ? 1 : PlantsPerPlot;

        // Watering is charged for every plant in every plot, so the whole island must fit the focus pool.
        var focusPerPlot = input.Watered ? WaterFocusPerPlant(input.FarmingSpec) * plants : 0;
        var focusCost = focusPerPlot * plots;
        var focusAvailable = focusCost <= Math.Max(0, input.FocusPool);
        if (!focusAvailable) focusCost = 0;

        // A matching city gives +10%. BonusCities is a list because Teasel and Mullein each
        // have two bonus cities. Brecilien is only ever a crop bonus - never a herb or pasture.
        var cityMatches = activity.BonusCities.Any(city =>
                              string.Equals(input.IslandCity, city, StringComparison.OrdinalIgnoreCase))
                          || (!activity.IsPasture && !activity.IsHerb
                              && string.Equals(input.IslandCity, BrecilienCity, StringComparison.OrdinalIgnoreCase));
        var planting = activity.PlantingBonus > 0 && cityMatches ? activity.PlantingBonus : 0;

        // Produce is 3-6 per harvested seed (4.5 average). Premium doubles it; a matching
        // city adds +10%. Farming spec no longer multiplies produce - it only drives focus.
        var yield = activity.BaseYield * plants * (1d + planting);
        if (input.Premium && !activity.IsPasture)
            yield *= IslandCatalog.PremiumProduceMultiplier;

        // Seed return expectation: min(1,p) + max(0,p-1) where p is the watered tier total.
        var seedReturn = IslandCatalog.ExpectedSeedReturn(
            activity.SeedReturn + (focusAvailable && input.Watered ? activity.WateredSeedBonus : 0));

        // Byproducts. Earthworms come from every crop/herb seed; Premium doubling is a
        // separate, default-off toggle. Animal goods/meat/offspring are wiki totals.
        string byproductId = "";
        double byproductYield = 0;
        double byproductRevenue = 0;
        double animalProductYield = 0;
        double meatYield = 0;
        double offspringYield = 0;
        if (!activity.IsPasture)
        {
            byproductId = IslandCatalog.EarthwormItemId;
            var wormPerSeed = IslandCatalog.EarthwormPerSeed
                              * (input.Premium && input.PremiumDoublesEarthworms ? 2d : 1d);
            byproductYield = wormPerSeed * plants;
            // Never fabricate a margin from a missing price.
            if (input.Prices.TryGetValue(byproductId, out var wormPrice) && wormPrice > 0)
                byproductRevenue = byproductYield * wormPrice;
        }
        else
        {
            var productBonus = activity.BonusCities.Any(city =>
                string.Equals(input.IslandCity, city, StringComparison.OrdinalIgnoreCase))
                ? IslandCatalog.CityYieldBonus : 0d;
            animalProductYield = IslandCatalog.AnimalProductPerCycle * (1d + productBonus);
            meatYield = IslandCatalog.MeatPerAnimal;
            offspringYield = activity.OffspringYield;
        }

        // Premium halves an animal's growth time, so a pasture runs twice as many cycles/day.
        var cyclesPerDay = activity.CyclesPerDay;
        if (input.Premium && activity.IsPasture) cyclesPerDay *= 2d;

        var tax = input.Premium ? 0.04 : 0.08;
        // A caller that supplies a channel pair pays the posting fee through ChannelPricing;
        // the legacy PostSell flag keeps older callers' behaviour unchanged.
        var fee = input.SellChannel is { } sell
            ? ChannelPricing.SetupFeeRate(sell)
            : input.PostSell ? FlipCalculator.SetupFeeRate : 0d;
        var net = 1d - tax - fee;

        var inputCost = activity.IsPasture
            ? seedPrice + activity.FeedCost * (input.FavouriteFeed ? 0.5 : 1)
            : plants * seedPrice * (1d - seedReturn);
        var pricesKnown = seedKnown && outputKnown && seedPrice > 0 && outputPrice > 0;
        var profitCycle = pricesKnown
            ? yield * outputPrice * net - inputCost + byproductRevenue * net
            : 0;
        var perDay = profitCycle * cyclesPerDay;

        return new IslandResult(
            activity.Id, activity.OutputId, activity.IsPasture,
            seedKnown ? plants * seedPrice : 0, focusCost, yield, outputKnown ? outputPrice : 0,
            profitCycle, cyclesPerDay, perDay,
            perDay * plots, pricesKnown, focusAvailable,
            byproductId, byproductYield, byproductRevenue,
            animalProductYield, meatYield, offspringYield);
    }
}
