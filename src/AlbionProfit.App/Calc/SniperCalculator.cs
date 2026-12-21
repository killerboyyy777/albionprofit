namespace AlbionProfit.App.Calc;

public sealed record LiveOrder(
    string ItemId,
    string City,
    int Quality,
    long Price,
    long Amount,
    double Volume7d,
    DateTimeOffset ObservedAt,
    string Character);

public sealed record SnipeRow(
    string ItemId,
    string City,
    int Quality,
    long Price,
    double BaselineAverage,
    double GapPercent,
    double BmBuy,
    double Margin,
    bool IsDeal,
    double Volume7d,
    DateTimeOffset ObservedAt,
    string Character);

/// <summary>
/// Sniper margins adapted from AlbionSnipe's snipeEval: buy cheap under its own
/// baseline, exit at the Black Market buy order, net of tax and the gesture's fee.
/// </summary>
public static class SniperCalculator
{
    public static SnipeRow Evaluate(
        LiveOrder order,
        double baselineAverage,
        double bmBuy,
        bool premium,
        ExitGesture exit,
        double minVolume = 10,
        double maxAgeHours = 2,
        DateTimeOffset? now = null,
        double? accountRate = null)
    {
        var tax = TaxResolver.RateFor(premium, accountRate);
        var fee = exit == ExitGesture.PostSellOrder ? FlipCalculator.SetupFeeRate : 0d;
        var margin = bmBuy > 0 ? bmBuy * (1d - tax - fee) - order.Price : double.NegativeInfinity;
        var gap = baselineAverage > 0 ? (order.Price / baselineAverage - 1d) * 100d : 0d;
        var age = (now ?? DateTimeOffset.UtcNow) - order.ObservedAt;
        var deal = bmBuy > 0 && margin > 0 && gap < 0
                   && order.Volume7d >= minVolume
                   && age.TotalHours <= maxAgeHours;

        return new SnipeRow(
            order.ItemId, order.City, order.Quality, order.Price, baselineAverage, gap, bmBuy,
            double.IsNegativeInfinity(margin) ? 0 : margin, deal, order.Volume7d, order.ObservedAt, order.Character);
    }
}
