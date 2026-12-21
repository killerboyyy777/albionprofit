namespace AlbionProfit.App.Calc;

public sealed record Channel(string Name, long BuyPrice, long SellPrice, double NetProfit);

/// <summary>Picks the better exit channel: Black Market instant fill or a city sell.</summary>
public static class BestChannel
{
    /// <summary>
    /// Net proceeds use the same additive fee model as CraftingCalculator and
    /// FlipCalculator: tax and setup are each rounded up once on the gross. The Black
    /// Market is always an instant fill (tax only); the city leg pays setup only when
    /// it is actually posted as an order. The channel defaults to Order so existing
    /// four-argument callers keep the historical "posted city sell" behaviour.
    /// </summary>
    public static Channel Pick(long buyCost, long bmBuyOrder, long citySellPrice,
        double taxRate, MarketChannel sellChannel = MarketChannel.Order,
        double setupFeeRate = FlipCalculator.SetupFeeRate)
    {
        var bmNet = bmBuyOrder > 0
            ? bmBuyOrder - FlipCalculator.Fees(bmBuyOrder, taxRate, 0d).Tax - buyCost
            : double.NegativeInfinity;
        var citySetupRate = sellChannel == MarketChannel.Order ? setupFeeRate : 0d;
        var (cityTax, citySetup) = FlipCalculator.Fees(citySellPrice, taxRate, citySetupRate);
        var cityNet = citySellPrice > 0
            ? citySellPrice - cityTax - citySetup - buyCost
            : double.NegativeInfinity;

        if (double.IsNegativeInfinity(bmNet) && double.IsNegativeInfinity(cityNet))
            return new Channel("None", buyCost, 0, 0);

        return bmNet >= cityNet
            ? new Channel("Black Market", buyCost, bmBuyOrder, bmNet)
            : new Channel("Best city", buyCost, citySellPrice, cityNet);
    }
}
