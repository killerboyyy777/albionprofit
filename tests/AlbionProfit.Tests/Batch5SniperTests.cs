using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Batch 5 finding 6: FreshBlackMarketBid must treat an undated Black Market bid as
/// missing/stale, in lock-step with FreshPrice.IsStale and SnapshotPrices.IsFresh (a
/// null price timestamp is stale). The old code fell back to ObservedUtc and let an
/// undated bid count as fresh. The entry-side age check stays intact and is guarded
/// here so the fix cannot silently drop it.
/// </summary>
public sealed class Batch5SniperTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(2);

    private static MarketQuote Bid(long price, DateTimeOffset? buyAt, DateTimeOffset observedUtc) => new(
        "europe", "T4_CLOTH", "Black Market", 1, 0, null, price, buyAt, observedUtc,
        QuoteSource.Rest, 0);

    private static LiveOrder FreshOrder() =>
        new("T4_CLOTH", "Bridgewatch", 1, 500, 1, 500, Now, "Alice");

    private static SnipeRow Evaluate(LiveOrder order, MarketQuote? bm) =>
        SniperCalculator.Evaluate(order, 700, SniperViewModel.FreshBlackMarketBid(bm, Now, MaxAge), false,
            ExitGesture.FillBuyOrder, maxAgeHours: MaxAge.TotalHours, now: Now);

    [Fact]
    public void UndatedBidIsZeroAndDoesNotMarkADealEvenWithAFreshEntryOrder()
    {
        // BuyPriceMaxAt is null but the observation is fresh - the old fallback used
        // ObservedUtc here and turned this into a live 900 bid.
        var undated = Bid(900, null, Now - TimeSpan.FromMinutes(30));

        Assert.Equal(0, SniperViewModel.FreshBlackMarketBid(undated, Now, MaxAge));

        var row = Evaluate(FreshOrder(), undated);
        Assert.False(row.IsDeal);
        Assert.Equal(0, row.Margin);
    }

    [Fact]
    public void DatedFreshBidStillMarksADeal()
    {
        var fresh = Bid(900, Now - TimeSpan.FromMinutes(30), Now - TimeSpan.FromMinutes(30));

        Assert.Equal(900, SniperViewModel.FreshBlackMarketBid(fresh, Now, MaxAge));

        var row = Evaluate(FreshOrder(), fresh);
        Assert.True(row.IsDeal);
        Assert.Equal(328, row.Margin, 0); // 900 * 0.92 - 500
    }

    [Fact]
    public void DatedStaleBidIsStillRejected()
    {
        var stale = Bid(900, Now - TimeSpan.FromHours(20), Now - TimeSpan.FromMinutes(30));

        Assert.Equal(0, SniperViewModel.FreshBlackMarketBid(stale, Now, MaxAge));

        var row = Evaluate(FreshOrder(), stale);
        Assert.False(row.IsDeal);
        Assert.Equal(0, row.Margin);
    }

    [Fact]
    public void StaleEntryOrderIsStillRejectedEvenWithADatedFreshBid()
    {
        // The entry-side age check lives in SniperCalculator and must stay intact.
        var fresh = Bid(900, Now - TimeSpan.FromMinutes(30), Now - TimeSpan.FromMinutes(30));
        var staleOrder = new LiveOrder("T4_CLOTH", "Bridgewatch", 1, 500, 1, 500,
            Now - TimeSpan.FromHours(5), "Alice");

        Assert.Equal(900, SniperViewModel.FreshBlackMarketBid(fresh, Now, MaxAge));
        Assert.False(Evaluate(staleOrder, fresh).IsDeal);
    }
}
