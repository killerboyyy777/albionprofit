namespace AlbionProfit.App.Calc;

/// <summary>
/// Buy at the city's lowest sell order; exit either by filling a standing buy order
/// (sales tax only) or by posting a sell order (sales tax plus the 2.5% setup fee).
///
/// Fee model (sourced correction 9): both fees are whole-silver charges, so each is
/// rounded UP once. They are ADDITIVE on the order's gross value: a 100,000 sale with
/// 4% tax and a posted order pays 4,000 tax + 2,500 setup and nets 93,500. The earlier
/// multiplicative model (setup on after-tax proceeds) overstated proceeds and is gone.
/// </summary>
public static class FlipCalculator
{
    public const double SetupFeeRate = 0.025;

    public static FlipResult Calculate(FlipInput input, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(input);

        var at = now ?? DateTimeOffset.UtcNow;
        var taxRate = input.Premium ? Math.Min(input.TaxRate, 0.04) : input.TaxRate;
        var setupRate = input.Gesture == ExitGesture.PostSellOrder ? SetupFeeRate : 0d;
        var (tax, setupFee) = Fees(input.SellPrice, taxRate, setupRate);

        var gross = input.SellPrice - (double)input.BuyPrice;
        var net = gross - tax - setupFee;
        var roi = input.BuyPrice > 0 ? net / input.BuyPrice * 100d : 0d;
        var hours = Math.Max(input.TimePerAction.TotalHours, 1d / 3600d);
        var perHour = net / hours;

        var reject = RejectReason(input, at, tax, setupFee);

        // The freshest observation drives the visible price age; a captured live order
        // is reported as live, otherwise the row is explicitly a snapshot estimate.
        var oldest = Oldest(input.BuyPriceAt, input.SellPriceAt);
        var age = oldest is null ? (TimeSpan?)null : at - oldest.Value;
        var source = string.Equals(input.PriceSource, "live", StringComparison.OrdinalIgnoreCase)
            ? "live" : "snapshot";

        return new FlipResult(
            input.ItemId, input.BuyCity, input.SellCity, input.Quality, input.Gesture,
            input.BuyPrice, input.SellPrice, gross, tax, setupFee, net, roi, perHour,
            input.Volume7d, input.Median7d, reject.Length == 0, reject, source, age);
    }

    /// <summary>
    /// Rounds each fee up once on the GROSS order value (no fractional per-unit doubles).
    /// The setup fee is additive: 100,000 × 4% = 4,000 tax and 100,000 × 2.5% = 2,500
    /// setup, for 93,500 net. It is never charged on after-tax proceeds.
    /// </summary>
    public static (double Tax, double SetupFee) Fees(long price, double taxRate, double setupRate)
    {
        var tax = Math.Ceiling(price * Math.Clamp(taxRate, 0d, 1d));
        var setup = setupRate > 0 ? Math.Ceiling(price * Math.Clamp(setupRate, 0d, 1d)) : 0d;
        return (tax, setup);
    }

    private static DateTimeOffset? Oldest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first
        : (first.Value <= second.Value ? first : second);

    private static string RejectReason(FlipInput input, DateTimeOffset now, double tax, double setupFee)
    {
        var filters = input.Filters;

        if (input.BuyPrice <= 0 || input.SellPrice <= 0) return "Missing order";
        if (input.Tier > input.TierCap) return "Above tier cap";
        if (input.Enchantment > input.EnchantCap) return "Above enchant cap";
        if (input.SellPrice - tax - setupFee <= input.BuyPrice) return "No net profit";

        if (filters.MinVolume7d > 0 && input.Volume7d < filters.MinVolume7d) return "Low volume";

        if (filters.MaxPriceAge > TimeSpan.Zero)
        {
            if (input.BuyPriceAt is null || input.SellPriceAt is null) return "Unknown price age";
            if (now - input.BuyPriceAt.Value > filters.MaxPriceAge
                || now - input.SellPriceAt.Value > filters.MaxPriceAge)
                return "Stale price";
        }

        if (filters.TrollMultiple > 1 && input.Median7d > 0)
        {
            if (input.BuyPrice > input.Median7d * filters.TrollMultiple) return "Troll price";
            var sellMedian = input.SellMedian7d ?? input.Median7d;
            if (sellMedian > 0 && input.SellPrice > sellMedian * filters.TrollMultiple) return "Troll price";
        }

        return "";
    }
}
