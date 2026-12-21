namespace AlbionProfit.App.Calc;

/// <summary>Daily bonus resets at 10:00 UTC; 10/20% are added to PB before RRR.</summary>
public static class DailyBonus
{
    /// <summary>
    /// The bonus is constant across the 24 h, and 10% applies nine days in ten. Auto is
    /// only the default; a 20% day is set explicitly through the manual selector.
    /// </summary>
    public static int Auto(DateTimeOffset now) => 10;

    public static int FromSelector(string selector) =>
        string.Equals(selector, "20", StringComparison.Ordinal) ? 20 : 10;
}
