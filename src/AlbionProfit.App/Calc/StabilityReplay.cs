namespace AlbionProfit.App.Calc;

public sealed record PriceDay(DateTimeOffset Date, double Buy, double Sell);

public sealed record StabilityResult(int Days, int ProfitableDays, double HitRate);

/// <summary>Replays today's trade against recent price series; needs at least 5 days.</summary>
public static class StabilityReplay
{
    public static StabilityResult Replay(double buy, double sell, double taxRate,
        IReadOnlyList<PriceDay> history, int days = 21, int minimumDays = 5,
        double buySetupRate = 0, double sellSetupRate = 0)
    {
        var window = history.Where(day => day.Buy > 0 && day.Sell > 0)
            .OrderByDescending(day => day.Date).Take(days).ToArray();
        if (window.Length < minimumDays || buy <= 0 || sell <= 0)
            return new StabilityResult(0, 0, 0);

        // Replay today's trade at each historical buy/sell price ratio. The sell leg
        // pays tax + its own setup rate on the sale; the buy leg pays its own setup
        // rate on the purchase. Folding the buy fee into the sell-side rate would
        // charge it against the sale instead and misprice marginal routes.
        var profitable = window.Count(day => day.Buy > 0
            && buy * (day.Sell / day.Buy) * (1d - taxRate - sellSetupRate)
               - buy * (1d + buySetupRate) > 0);
        return new StabilityResult(window.Length, profitable, profitable / (double)window.Length);
    }
}
