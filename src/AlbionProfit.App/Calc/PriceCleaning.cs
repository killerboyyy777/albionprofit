namespace AlbionProfit.App.Calc;

public sealed record DailyCityAverage(string City, DateTimeOffset Date, long AvgPrice, long ItemCount);

public sealed record CleanPrice(
    long Value,
    long Normal,
    double SpikePercent,
    DateTimeOffset? AsOf,
    bool Suspicious,
    bool Capped,
    string Source);

public enum PriceKind
{
    CityAsk,
    MaterialAsk,
    BlackMarket
}

/// <summary>
/// A single normal price per item/quality and hard caps around it, shared by every
/// calculator. Manual overrides win; stale orders are ignored.
/// </summary>
public sealed class PriceCleaner
{
    public const double HardCapMultiple = 1.4;
    /// <summary>Below-floor rejection is an ASK-only rule; bids use <see cref="CleanBid"/>.</summary>
    public const double FloorMultiple = 0.5;
    public const double MaterialTrustThreshold = 1.25;
    public const long AbsurdAsk = 1_000_000_000L;
    public static readonly TimeSpan OrderMaxAge = TimeSpan.FromHours(24);
    public static readonly TimeSpan ArtifactMaxAge = TimeSpan.FromHours(72);

    public CleanPrice CleanAsk(
        long ask,
        long normal,
        DateTimeOffset? asOf,
        DateTimeOffset now,
        PriceKind kind,
        bool artifact = false,
        long? manual = null)
    {
        if (manual.HasValue)
            return new CleanPrice(manual.Value, normal, Spike(manual.Value, normal), asOf, false, false, "manual");

        if (asOf.HasValue
            && now - asOf.Value > (artifact ? ArtifactMaxAge : OrderMaxAge))
            return new CleanPrice(0, normal, Spike(ask, normal), asOf, true, false, "stale");

        // A non-positive ask is missing data, not a real price. Never let it through
        // as a negative or zero value that downstream math can treat as free silver.
        if (ask <= 0)
            return new CleanPrice(0, normal, Spike(ask, normal), asOf, true, false, "missing");

        var spike = Spike(ask, normal);
        if (kind == PriceKind.MaterialAsk && normal > 0 && spike <= (MaterialTrustThreshold - 1) * 100)
            return new CleanPrice(normal, normal, spike, asOf, false, false, "normal");

        var cap = normal > 0 ? (long)Math.Floor(normal * HardCapMultiple) : long.MaxValue;
        // Without a normal there is no relative cap; an absurd absolute ask is
        // unusable data, not a price to feed into a calculator.
        if (normal <= 0 && ask >= AbsurdAsk)
            return new CleanPrice(0, normal, Spike(ask, normal), asOf, true, true, "missing");
        var capped = ask > cap;
        var value = Math.Min(ask, cap);
        var suspicious = normal > 0 && value < normal * FloorMultiple;
        if (suspicious)
            // A below-floor ask is bad data, not a cheap price. No caller reads
            // Suspicious, so hand calculators 0 (the missing-price state) instead of
            // letting them treat it as a bargain. Keep the real source label so
            // diagnostics still say where the rejected ask came from.
            return new CleanPrice(0, normal, spike, asOf, true, capped, kind.ToString());
        return new CleanPrice(value, normal, spike, asOf, suspicious, capped, kind.ToString());
    }

    /// <summary>
    /// Cleans a standing bid in an ordinary city. The below-floor rule is deliberately
    /// ASK-only: a low bid is a legitimate order (or a troll order the calculator can
    /// filter), not free silver, so zeroing it hid real demand. Staleness, missing-data
    /// and the 1.4× normal cap still apply; Black Market bids use <see cref="BlackMarket"/>.
    /// </summary>
    public CleanPrice CleanBid(
        long bid,
        long normal,
        DateTimeOffset? asOf,
        DateTimeOffset now,
        bool artifact = false,
        long? manual = null)
    {
        if (manual.HasValue)
            return new CleanPrice(manual.Value, normal, Spike(manual.Value, normal), asOf, false, false, "manual");

        if (asOf.HasValue
            && now - asOf.Value > (artifact ? ArtifactMaxAge : OrderMaxAge))
            return new CleanPrice(0, normal, Spike(bid, normal), asOf, true, false, "stale");

        if (bid <= 0)
            return new CleanPrice(0, normal, Spike(bid, normal), asOf, true, false, "missing");

        var spike = Spike(bid, normal);
        var cap = normal > 0 ? (long)Math.Floor(normal * HardCapMultiple) : long.MaxValue;
        // Without a normal there is no relative cap; an absurd absolute bid is
        // unusable data, not a price to feed into a calculator.
        if (normal <= 0 && bid >= AbsurdAsk)
            return new CleanPrice(0, normal, spike, asOf, true, true, "missing");
        var capped = bid > cap;
        var value = Math.Min(bid, cap);
        // No FloorMultiple rejection here: a bid below 0.5× normal is kept.
        return new CleanPrice(value, normal, spike, asOf, false, capped, "CityBid");
    }

    /// <summary>
    /// Live buy order beats last daily average, then 7-day average. Black Market bids are
    /// legitimately above city normals, so they get the wider BM multiple (2×) rather than
    /// the global 1.4× CityAsk cap. Without this, snapshots were truncated at write/read
    /// time and the scanner's 2× cap had nothing left to recover.
    /// </summary>
    public CleanPrice BlackMarket(long? liveBuy, long? lastDaily, long? avg7, long normal)
    {
        var (value, source) = liveBuy is > 0 ? (liveBuy.Value, "live")
            : lastDaily is > 0 ? (lastDaily.Value, "daily")
            : avg7 is > 0 ? (avg7.Value, "7d")
            : (0L, "missing");
        var cap = normal > 0
            ? (long)Math.Floor(normal * SourcedAssumptions.BlackMarketCapMultiple)
            : long.MaxValue;
        var capped = value > cap;
        return new CleanPrice(Math.Min(value, cap), normal, Spike(value, normal), null, false, capped, $"bm-{source}");
    }

    /// <summary>Per-city daily averages → median across cities per day → median of the last 30 medians.</summary>
    public static long MonthlyNormal(IReadOnlyList<DailyCityAverage> data, DateTimeOffset now)
    {
        var dailyMedians = data
            .Where(point => point.AvgPrice > 0 && point.Date >= now.AddDays(-30) && point.Date <= now)
            .GroupBy(point => point.Date.Date)
            .OrderBy(group => group.Key)
            .Select(group => Median(group.Select(point => (double)point.AvgPrice).ToArray()))
            .TakeLast(30)
            .ToArray();
        return dailyMedians.Length < 3 ? 0 : (long)Math.Round(Median(dailyMedians));
    }

    /// <summary>Per-city 7-day sum (the same unit as HistoryStats.Volume).</summary>
    public static double Volume7d(IReadOnlyList<DailyCityAverage> data, DateTimeOffset now) =>
        data.Where(point => point.Date >= now.AddDays(-7))
            .GroupBy(point => point.City, StringComparer.Ordinal)
            .Select(group => (double)group.Sum(point => point.ItemCount))
            .DefaultIfEmpty(0)
            .Max();

    private static double Spike(long value, long normal) =>
        normal > 0 ? (value / (double)normal - 1d) * 100d : 0d;

    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(value => value).ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2d;
    }
}
