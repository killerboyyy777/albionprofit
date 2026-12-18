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
    double ProfitPerPlot,
    double TotalIslandProfit,
    bool PricesKnown,
    bool FocusAvailable);

/// <summary>Plot and pasture cycles: buy at the island city, sell there with tax and setup fee.</summary>
public static class IslandCalculator
{
    public static IslandResult Calculate(IslandInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var activity = IslandCatalog.Find(input.ActivityId);
        if (activity is null)
            return new IslandResult(input.ActivityId, "", false, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, true);

        var seedKnown = input.Prices.TryGetValue(activity.Id, out var seedPrice);
        var outputKnown = input.Prices.TryGetValue(activity.OutputId, out var outputPrice);
        var focusCost = input.Watered ? activity.WaterFocus : 0;
        var focusAvailable = focusCost <= Math.Max(0, input.FocusPool);
        if (!focusAvailable) focusCost = 0;

        var planting = string.Equals(input.IslandCity, activity.PlantingBonus > 0 ? input.City : "", StringComparison.Ordinal)
                       ? activity.PlantingBonus : 0;
        var bonus = Math.Max(0, input.FarmingSpec) * activity.YieldBonusPerSpec + planting
                    + (focusAvailable && input.Watered ? 0.59 : 0);
        var yield = activity.BaseYield * (1d + bonus);

        var tax = input.Premium ? 0.04 : 0.08;
        var fee = input.PostSell ? FlipCalculator.SetupFeeRate : 0d;
        var netOutput = outputPrice * (1d - tax - fee);
        var inputCost = activity.IsPasture
            ? seedPrice + activity.FeedCost * (input.FavouriteFeed ? 0.5 : 1)
            : seedPrice * (1d - activity.SeedReturn);
        var pricesKnown = seedKnown && outputKnown && seedPrice > 0 && outputPrice > 0;
        var profitCycle = pricesKnown ? yield * netOutput - inputCost : 0;
        var perDay = profitCycle * activity.CyclesPerDay;

        return new IslandResult(
            activity.Id, activity.OutputId, activity.IsPasture,
            seedKnown ? seedPrice : 0, focusCost, yield, outputKnown ? outputPrice : 0,
            profitCycle, activity.CyclesPerDay, perDay, perDay,
            perDay * Math.Max(0, input.Plots), pricesKnown, focusAvailable);
    }
}
