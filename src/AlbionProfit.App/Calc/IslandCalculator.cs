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
    bool PostSell = true)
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
    bool FocusAvailable);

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

    /// <summary>Brecilien's island bonus covers every crop plot, not just one crop.</summary>
    public const string BrecilienCity = "Brecilien";

    /// <summary>
    /// Watering focus per plant falls linearly from 1000 at spec 0 to 125 at full spec:
    /// 1000 - (1000 - 125) * spec / FullFarmingSpec. The active spec is clamped to [0, 100],
    /// so a zero or out-of-range profile value cannot produce a negative or free watering cost.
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

        // The +10% applies in the city whose local production bonus covers this crop or herb;
        // Brecilien grants it to every plot. Pastures keep their own (empty) city list.
        var cityMatches = string.Equals(input.IslandCity, activity.BonusCity, StringComparison.OrdinalIgnoreCase)
                          || (!activity.IsPasture
                              && string.Equals(input.IslandCity, BrecilienCity, StringComparison.OrdinalIgnoreCase));
        var planting = activity.PlantingBonus > 0 && cityMatches ? activity.PlantingBonus : 0;
        var bonus = Math.Max(0, input.FarmingSpec) * activity.YieldBonusPerSpec + planting;
        var yield = activity.BaseYield * plants * (1d + bonus);

        // Premium gives +100% crop yield. Pastures are never boosted by Premium.
        if (input.Premium && !activity.IsPasture) yield *= 2d;

        // Focus belongs on the seed return: per-tier base plus the tier's watering bonus.
        var seedReturn = activity.SeedReturn + (focusAvailable && input.Watered ? activity.WateredSeedBonus : 0);

        var tax = input.Premium ? 0.04 : 0.08;
        var fee = input.PostSell ? FlipCalculator.SetupFeeRate : 0d;
        var netOutput = outputPrice * (1d - tax - fee);
        var inputCost = activity.IsPasture
            ? seedPrice + activity.FeedCost * (input.FavouriteFeed ? 0.5 : 1)
            : plants * seedPrice * (1d - seedReturn);
        var pricesKnown = seedKnown && outputKnown && seedPrice > 0 && outputPrice > 0;
        var profitCycle = pricesKnown ? yield * netOutput - inputCost : 0;
        var perDay = profitCycle * activity.CyclesPerDay;

        return new IslandResult(
            activity.Id, activity.OutputId, activity.IsPasture,
            seedKnown ? plants * seedPrice : 0, focusCost, yield, outputKnown ? outputPrice : 0,
            profitCycle, activity.CyclesPerDay, perDay,
            perDay * plots, pricesKnown, focusAvailable);
    }
}
