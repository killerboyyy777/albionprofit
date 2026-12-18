namespace AlbionProfit.App.Calc;

/// <summary>Position sizing and warning flags shared by the calculators and optimizer.</summary>
public static class OptimizationHelpers
{
    public static long PositionQuantity(double budget, double unitCost, double volume7d,
        double ageHours = 0, double volumeFraction = 0.10)
    {
        if (unitCost <= 0) return 0;
        var cap = Math.Min(budget / unitCost, Math.Max(0, volume7d) * volumeFraction);
        return (long)Math.Floor(cap * Math.Pow(0.5, Math.Max(0, ageHours) / 24d));
    }

    public static IReadOnlyList<string> Warnings(double marginPercent, double spikePercent,
        double monthlySwingPercent, double volume7d)
    {
        var warnings = new List<string>();
        if (marginPercent > 300) warnings.Add("Margin over 300%");
        else if (marginPercent > 100 && volume7d < 10) warnings.Add("High margin on thin volume");
        if (spikePercent > 25) warnings.Add("Price spike over 25%");
        if (Math.Abs(monthlySwingPercent) > 60) warnings.Add("Monthly swing over 60%");
        return warnings;
    }
}
