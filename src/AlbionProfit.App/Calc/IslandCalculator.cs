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

    /// <summary>Watering improves seed return, not crop yield.</summary>
    private const double FocusSeedReturnBonus = 0.59;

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

        // Watering is charged for every plot, so the whole island must fit the focus pool.
        var focusPerPlot = input.Watered ? activity.WaterFocus * plants : 0;
        var focusCost = focusPerPlot * plots;
        var focusAvailable = focusCost <= Math.Max(0, input.FocusPool);
        if (!focusAvailable) focusCost = 0;

        // The +10% only applies in the city whose local production bonus covers this crop or herb.
        var planting = activity.PlantingBonus > 0
                       && string.Equals(input.IslandCity, activity.BonusCity, StringComparison.OrdinalIgnoreCase)
            ? activity.PlantingBonus : 0;
        var bonus = Math.Max(0, input.FarmingSpec) * activity.YieldBonusPerSpec + planting;
        var yield = activity.BaseYield * plants * (1d + bonus);

        // Focus belongs on the seed return: base chance plus the watering bonus per plant.
        var seedReturn = activity.SeedReturn + (focusAvailable && input.Watered ? FocusSeedReturnBonus : 0);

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
