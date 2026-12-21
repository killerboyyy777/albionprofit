namespace AlbionProfit.App.Calc;

/// <summary>Weighted prices from real trades, or null when no actuals exist.</summary>
public sealed record ActualBasis(double? BuyPrice, double? SellPrice, int BuyLegs, int SellLegs)
{
    public bool HasBuy => BuyPrice is > 0;
    public bool HasSell => SellPrice is > 0;
}

public static class ActualCostBasis
{
    public static ActualBasis From(IEnumerable<Journal.ActualTrade> trades)
    {
        double buyTotal = 0, sellTotal = 0;
        long buyQty = 0, sellQty = 0;
        var buyLegs = 0;
        var sellLegs = 0;
        foreach (var trade in trades)
        {
            if (string.Equals(trade.Side, "buy", StringComparison.OrdinalIgnoreCase))
            {
                buyTotal += trade.UnitPrice * trade.Quantity;
                buyQty += trade.Quantity;
                buyLegs++;
            }
            else if (string.Equals(trade.Side, "sell", StringComparison.OrdinalIgnoreCase))
            {
                sellTotal += trade.UnitPrice * trade.Quantity;
                sellQty += trade.Quantity;
                sellLegs++;
            }
        }
        return new ActualBasis(
            buyQty > 0 ? buyTotal / buyQty : null,
            sellQty > 0 ? sellTotal / sellQty : null,
            buyLegs, sellLegs);
    }
}
