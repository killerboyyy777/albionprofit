namespace AlbionProfit.App.Calc;

public sealed record PriceDay(DateTimeOffset Date, double Buy, double Sell);

public sealed record StabilityResult(int Days, int ProfitableDays, double HitRate);

/// <summary>Replays today's trade against recent price series; needs at least 5 days.</summary>
public static class StabilityReplay
{
    public static StabilityResult Replay(double buy, double sell, double taxRate,
        IReadOnlyList<PriceDay> history, int days = 21, int minimumDays = 5)
    {
        var window = history.Where(day => day.Buy > 0 && day.Sell > 0)
            .OrderByDescending(day => day.Date).Take(days).ToArray();
        if (window.Length < minimumDays || buy <= 0 || sell <= 0)
            return new StabilityResult(0, 0, 0);

        // Replay today's trade at each historical buy/sell price ratio.
        var profitable = window.Count(day => day.Buy > 0
                                             && buy * (day.Sell / day.Buy) * (1d - taxRate) - buy > 0);
        return new StabilityResult(window.Length, profitable, profitable / (double)window.Length);
    }
}
