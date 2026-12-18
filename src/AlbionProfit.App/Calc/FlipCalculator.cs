namespace AlbionProfit.App.Calc;

/// <summary>
/// Buy at the city's lowest sell order; exit either by filling a standing buy order
/// (sales tax only) or by posting a sell order (sales tax plus the 2.5% setup fee).
/// </summary>
public static class FlipCalculator
{
    public const double SetupFeeRate = 0.025;

    public static FlipResult Calculate(FlipInput input, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(input);

        var taxRate = input.Premium ? Math.Min(input.TaxRate, 0.04) : input.TaxRate;
        var tax = input.SellPrice * taxRate;
        var setupFee = input.Gesture == ExitGesture.PostSellOrder
            ? input.SellPrice * SetupFeeRate
            : 0d;
        var gross = input.SellPrice - (double)input.BuyPrice;
        var net = gross - tax - setupFee;
        var roi = input.BuyPrice > 0 ? net / input.BuyPrice * 100d : 0d;
        var hours = Math.Max(input.TimePerAction.TotalHours, 1d / 3600d);
        var perHour = net / hours;

        var reject = RejectReason(input, now ?? DateTimeOffset.UtcNow, taxRate);
        return new FlipResult(
            input.ItemId, input.BuyCity, input.SellCity, input.Quality, input.Gesture,
            input.BuyPrice, input.SellPrice, gross, tax, setupFee, net, roi, perHour,
            input.Volume7d, input.Median7d, reject.Length == 0, reject);
    }

    private static string RejectReason(FlipInput input, DateTimeOffset now, double taxRate)
    {
        var filters = input.Filters;

        if (input.BuyPrice <= 0 || input.SellPrice <= 0) return "Missing order";
        if (input.Tier > input.TierCap) return "Above tier cap";
        if (input.Enchantment > input.EnchantCap) return "Above enchant cap";
        if (input.SellPrice * (1d - taxRate
                - (input.Gesture == ExitGesture.PostSellOrder ? SetupFeeRate : 0d)) <= input.BuyPrice)
            return "No net profit";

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
