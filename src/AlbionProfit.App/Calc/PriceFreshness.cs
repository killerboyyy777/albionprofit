namespace AlbionProfit.App.Calc;

public sealed record FreshPrice(long Value, DateTimeOffset? AsOf, string Source)
{
    public bool IsMissing => Value <= 0;

    /// <summary>
    /// The shared staleness rule (also used by SnapshotPrices.IsFresh): an undated quote
    /// is stale because its age cannot be verified; a dated quote is stale once it is
    /// older than maxAge. Undated live orders are created as missing (Value &lt;= 0) by
    /// the scanners, so Pick already rejects them even before this check.
    /// </summary>
    public bool IsStale(DateTimeOffset now, TimeSpan maxAge) =>
        AsOf is null || now - AsOf.Value > maxAge;
}

/// <summary>Chooses the freshest price; a live captured quote wins when within its window.</summary>
public static class PriceFreshness
{
    public static FreshPrice Pick(DateTimeOffset now, TimeSpan maxAge, FreshPrice live, FreshPrice snapshot) =>
        !live.IsMissing && !live.IsStale(now, maxAge) ? live : snapshot;
}
