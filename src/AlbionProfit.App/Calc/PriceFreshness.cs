namespace AlbionProfit.App.Calc;

public sealed record FreshPrice(long Value, DateTimeOffset? AsOf, string Source)
{
    public bool IsMissing => Value <= 0;

    public bool IsStale(DateTimeOffset now, TimeSpan maxAge) =>
        AsOf is null || now - AsOf.Value > maxAge;
}

/// <summary>Chooses the freshest price; a live captured quote wins when within its window.</summary>
public static class PriceFreshness
{
    public static FreshPrice Pick(DateTimeOffset now, TimeSpan maxAge, FreshPrice live, FreshPrice snapshot) =>
        !live.IsMissing && !live.IsStale(now, maxAge) ? live : snapshot;
}
