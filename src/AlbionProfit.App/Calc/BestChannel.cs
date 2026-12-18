namespace AlbionProfit.App.Calc;

public sealed record Channel(string Name, long BuyPrice, long SellPrice, double NetProfit);

/// <summary>Picks the better exit channel: Black Market instant fill or a posted city sell.</summary>
public static class BestChannel
{
    public static Channel Pick(long buyCost, long bmBuyOrder, long citySellPrice,
        double taxRate, double setupFeeRate = FlipCalculator.SetupFeeRate)
    {
        var bmNet = bmBuyOrder > 0 ? bmBuyOrder * (1d - taxRate) - buyCost : double.NegativeInfinity;
        var cityNet = citySellPrice > 0
            ? citySellPrice * (1d - taxRate - setupFeeRate) - buyCost
            : double.NegativeInfinity;

        if (double.IsNegativeInfinity(bmNet) && double.IsNegativeInfinity(cityNet))
            return new Channel("None", buyCost, 0, 0);

        return bmNet >= cityNet
            ? new Channel("Black Market", buyCost, bmBuyOrder, bmNet)
            : new Channel("Best city", buyCost, citySellPrice, cityNet);
    }
}
