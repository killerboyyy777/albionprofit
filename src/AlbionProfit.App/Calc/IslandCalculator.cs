namespace AlbionProfit.App.Calc;

public sealed record IslandInput(
    string ActivityId,
    string City,
    bool Watered,
    int FarmingSpec,
    int Plots,
    double FocusPool,
    IReadOnlyDictionary<string, long> Prices);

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

/// <summary>Farming plots and pastures: one seed/animal, one growth cycle, per-day projection.</summary>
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

        var yield = activity.BaseYield + (focusAvailable && input.Watered ? 1d : 0d);
        yield *= 1d + Math.Max(0, input.FarmingSpec) * activity.YieldBonusPerSpec;
        var pricesKnown = seedKnown && outputKnown && seedPrice > 0 && outputPrice > 0;
        var profitCycle = pricesKnown ? yield * outputPrice - seedPrice : 0;
        var perDay = profitCycle * activity.CyclesPerDay;
        var plots = Math.Max(0, input.Plots);

        return new IslandResult(
            activity.Id, activity.OutputId, activity.IsPasture,
            seedKnown ? seedPrice : 0, focusCost, yield, outputKnown ? outputPrice : 0,
            profitCycle, activity.CyclesPerDay, perDay, perDay, perDay * plots,
            pricesKnown, focusAvailable);
    }
}
