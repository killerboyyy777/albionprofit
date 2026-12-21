namespace AlbionProfit.App.Calc;

/// <summary>How a trade leg is executed. Instant fills a standing order; Order posts one.</summary>
public enum MarketChannel
{
    Instant,
    Order
}

public sealed record MarketChannelPair(MarketChannel Buy, MarketChannel Sell)
{
    public static readonly MarketChannelPair Default = new(MarketChannel.Instant, MarketChannel.Instant);
}

public sealed record CityPair(string Buy, string Sell)
{
    public static CityPair Default(string city) => new(city, city);
}

/// <summary>
/// One place that decides which side of the order book a leg prices against and
/// whether it pays the posting fee. Buyers fill asks instantly / post bids as orders;
/// sellers fill bids instantly / post asks as orders.
/// </summary>
public static class ChannelPricing
{
    public static long PriceFor(MarketChannel channel, bool isBuy, long ask, long bid) =>
        isBuy
            ? (channel == MarketChannel.Instant ? ask : bid)
            : (channel == MarketChannel.Instant ? bid : ask);

    public static double SetupFeeRate(MarketChannel channel) =>
        channel == MarketChannel.Order ? FlipCalculator.SetupFeeRate : 0d;
}
