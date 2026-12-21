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
    bool PremiumDoublesEarthworms = false,
    /// <summary>Sell-leg prices (chosen city/channel) for inputs that are also sold, e.g. offspring.
    /// Falls back to <see cref="Prices"/> when absent so simple callers stay valid.</summary>
    IReadOnlyDictionary<string, long>? SellPrices = null,
    /// <summary>Account sales-tax rate. Falls back to the standard 8% when absent.</summary>
    double? TaxRate = null)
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
    double OffspringYield = 0,
    /// <summary>Revenue from selling animal products (eggs/milk), priced separately.</summary>
    double AnimalProductRevenue = 0,
    /// <summary>Revenue from selling the offspring (baby animals) of one cycle.</summary>
    double OffspringRevenue = 0,
    /// <summary>Revenue from butchering one grown animal into raw meat.</summary>
    double MeatRevenue = 0,
    /// <summary>ceil(gross sale value × setup rate), charged once when the sell leg is posted.</summary>
    double SellSetupFee = 0,
    /// <summary>ceil(purchase cost × setup rate), charged once when the buy leg is posted.</summary>
    double BuySetupFee = 0);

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

    /// <summary>
    /// Premium regenerates 10,000 focus per 24 h (wiki Focus page). It is added to the
    /// character's stored focus pool to form the daily watering budget; without Premium
    /// the budget is just the stored pool.
    /// </summary>
    public const double PremiumFocusIncomePer24h = 10_000d;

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
        var focusBudget = Math.Max(0, input.FocusPool)
                          + (input.Premium ? PremiumFocusIncomePer24h : 0d);
        var focusAvailable = focusCost <= focusBudget;
        if (!focusAvailable) focusCost = 0;

        // A matching city gives +10%. BonusCities is a list because Teasel and Mullein each
        // have two bonus cities. Brecilien is only ever a crop bonus - never a herb or pasture.
        var cityMatches = activity.BonusCities.Any(city =>
                              string.Equals(input.IslandCity, city, StringComparison.OrdinalIgnoreCase))
                          || (!activity.IsPasture && !activity.IsHerb
                              && string.Equals(input.IslandCity, BrecilienCity, StringComparison.OrdinalIgnoreCase));
        var planting = activity.PlantingBonus > 0 && cityMatches ? activity.PlantingBonus : 0;

        // A plot yields 3-6 harvests per seed (4.5 average) or ONE grown animal per
        // pasture cycle. Premium doubles crop produce only; a matching city adds +10%.
        // Farming spec drives watering focus, not produce count.
        var yield = activity.BaseYield * plants * (1d + planting);
        if (input.Premium && !activity.IsPasture)
            yield *= IslandCatalog.PremiumProduceMultiplier;

        // Seed return expectation: min(1,p) + max(0,p-1) where p is the watered tier total.
        var seedReturn = IslandCatalog.ExpectedSeedReturn(
            activity.SeedReturn + (focusAvailable && input.Watered ? activity.WateredSeedBonus : 0));

        // Byproducts. Earthworms come from every crop/herb seed; Premium doubling is a
        // separate, default-off toggle. Animal products, offspring and meat are separate
        // sales on top of the one grown animal, each booked only at a known price.
        string byproductId = "";
        double byproductYield = 0;
        double byproductRevenue = 0;
        double animalProductYield = 0;
        double meatYield = 0;
        double offspringYield = 0;
        double animalProductRevenue = 0;
        double offspringRevenue = 0;
        double meatRevenue = 0;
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
            // The wiki rate is 9 products per 22 h. A 44 h livestock cycle therefore
            // produces 18 products; under Premium the cycle is 22 h and produces 9.
            // Scaling by the EFFECTIVE hours keeps the daily rate identical: using the
            // fixed 44 h yield with doubled Premium cycles booked 36 products per 44 h,
            // twice the cited 9-per-22 h rate.
            var effectiveCycleHours = activity.CycleHours;
            if (input.Premium && activity.IsPasture) effectiveCycleHours /= 2d;
            animalProductYield = IslandCatalog.AnimalProductPerCycle
                                 * (effectiveCycleHours / IslandCatalog.AnimalProductHours)
                                 * (1d + productBonus);
            meatYield = IslandCatalog.MeatPerAnimal;
            offspringYield = activity.OffspringYield;
            if (!string.IsNullOrEmpty(activity.ProductItemId)
                && input.Prices.TryGetValue(activity.ProductItemId, out var productPrice) && productPrice > 0)
                animalProductRevenue = animalProductYield * productPrice;
            // Offspring are a SALE of baby animals, so they take the row's sell-leg price
            // (sell city/channel). The buy-leg price in Prices is the cost of the seed/baby.
            var sellPrices = input.SellPrices ?? input.Prices;
            if (sellPrices.TryGetValue(activity.Id, out var babyPrice) && babyPrice > 0)
                offspringRevenue = offspringYield * babyPrice;
            if (!string.IsNullOrEmpty(activity.MeatItemId)
                && input.Prices.TryGetValue(activity.MeatItemId, out var meatPrice) && meatPrice > 0)
                meatRevenue = meatYield * meatPrice;
        }

        // Premium halves an animal's growth time, so a pasture runs twice as many cycles/day.
        var cyclesPerDay = activity.CyclesPerDay;
        if (input.Premium && activity.IsPasture) cyclesPerDay *= 2d;

        var taxRate = TaxResolver.RateFor(input.Premium, input.TaxRate);
        // Both legs pay the 2.5% setup fee when posted (wiki lists "Create a Buy Order" too).
        // Each fee is additive on its own gross and rounded up once, like FlipCalculator.Fees.
        var sellChannel = input.SellChannel
                          ?? (input.PostSell ? MarketChannel.Order : MarketChannel.Instant);
        var sellFeeRate = ChannelPricing.SetupFeeRate(sellChannel);
        var buyFeeRate = ChannelPricing.SetupFeeRate(input.BuyChannel ?? MarketChannel.Instant);

        var inputCost = activity.IsPasture
            ? seedPrice + activity.FeedCost * (input.FavouriteFeed ? 0.5 : 1)
            : plants * seedPrice * (1d - seedReturn);
        var grossRevenue = yield * outputPrice + byproductRevenue
                           + animalProductRevenue + offspringRevenue + meatRevenue;
        var sellFee = Math.Ceiling(grossRevenue * sellFeeRate);
        var buyFee = Math.Ceiling(inputCost * buyFeeRate);
        var pricesKnown = seedKnown && outputKnown && seedPrice > 0 && outputPrice > 0;
        var profitCycle = pricesKnown
            ? grossRevenue * (1d - taxRate) - sellFee - inputCost - buyFee
            : 0;
        var perDay = profitCycle * cyclesPerDay;

        return new IslandResult(
            activity.Id, activity.OutputId, activity.IsPasture,
            seedKnown ? plants * seedPrice : 0, focusCost, yield, outputKnown ? outputPrice : 0,
            profitCycle, cyclesPerDay, perDay,
            perDay * plots, pricesKnown, focusAvailable,
            byproductId, byproductYield, byproductRevenue,
            animalProductYield, meatYield, offspringYield,
            animalProductRevenue, offspringRevenue, meatRevenue, sellFee, buyFee);
    }
}
