using AlbionProfit.App.Calc;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class SniperCalculatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static LiveOrder Order(long price, double volume = 500) =>
        new("T4_CLOTH", "Bridgewatch", 1, price, 2, volume, Now, "Alice");

    [Fact]
    public void CheapOrderUnderAverageWithBmBuyOrderIsADeal()
    {
        var row = SniperCalculator.Evaluate(Order(500), 700, 900, false, ExitGesture.FillBuyOrder,
            minVolume: 10, maxAgeHours: 2, now: Now);

        Assert.True(row.IsDeal);
        Assert.Equal(-28.6, row.GapPercent, 1);
        Assert.Equal(328, row.Margin, 0); // 900 * 0.92 - 500
        Assert.Equal(900, row.BmBuy);
    }

    [Fact]
    public void PremiumImprovesMarginButPostingAddsTheSetupFee()
    {
        var fill = SniperCalculator.Evaluate(Order(500), 700, 900, true, ExitGesture.FillBuyOrder, now: Now);
        var post = SniperCalculator.Evaluate(Order(500), 700, 900, true, ExitGesture.PostSellOrder, now: Now);

        Assert.Equal(364, fill.Margin, 0); // 900 * 0.96 - 500
        // Each fee rounds up once on gross: 900 - ceil(900*0.04)=36 - ceil(900*0.025)=23 - 500.
        Assert.Equal(341d, post.Margin, 1);
        Assert.True(fill.IsDeal);
        Assert.True(post.IsDeal);
    }

    [Fact]
    public void AboveAverageStaleOrThinOrdersAreNotDeals()
    {
        Assert.False(SniperCalculator.Evaluate(Order(800), 700, 900, false, ExitGesture.FillBuyOrder, now: Now).IsDeal);
        Assert.False(SniperCalculator.Evaluate(Order(500, 1), 700, 900, false, ExitGesture.FillBuyOrder, now: Now).IsDeal);
        var stale = new LiveOrder("T4_CLOTH", "Bridgewatch", 1, 500, 2, 500, Now - TimeSpan.FromHours(5), "Alice");
        Assert.False(SniperCalculator.Evaluate(stale, 700, 900, false, ExitGesture.FillBuyOrder, now: Now).IsDeal);
    }
}
