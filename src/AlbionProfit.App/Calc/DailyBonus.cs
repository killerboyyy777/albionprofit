namespace AlbionProfit.App.Calc;

/// <summary>Daily bonus resets at 10:00 UTC; 10/20% are added to PB before RRR.</summary>
public static class DailyBonus
{
    public static int Auto(DateTimeOffset now) => now.UtcDateTime.Hour >= 18 ? 20 : 10;

    public static int FromSelector(string selector) =>
        string.Equals(selector, "20", StringComparison.Ordinal) ? 20 : 10;
}
