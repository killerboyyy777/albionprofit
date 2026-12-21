using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Minimal counterexamples for optimizer normalization findings 5 and 6 and market
/// cache write-order findings 7 and 8.
/// </summary>
public sealed class PropertyOptimizerMarketTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static Opportunity Opp(string item, double profit, double roi, double silver) =>
        new("Flipper", "flip", item, "Black Market", profit, roi, silver, 1, 1, Now, 1);

    private static OptimizerWeights ProfitOnly => new()
    {
        SilverPerHour = 0, Roi = 0, AbsoluteProfit = 1, Risk = 0, Effort = 0
    };

    private static OptimizerWeights SilverOnly => new()
    {
        SilverPerHour = 1, Roi = 0, AbsoluteProfit = 0, Risk = 0, Effort = 0
    };

    // Finding 5: profit NaN vs 100 used to normalize both to 0.5 (NaN poisons Range),
    // leaving the stable tie in the original [nan, real] order. NaN must be worst.
    [Fact]
    public void Finding5_NanProfitNeverOutranksRealValue()
    {
        var nan = Opp("NAN_PROFIT", double.NaN, 5, 1000);
        var real = Opp("REAL_PROFIT", 100, 5, 1000);

        var ranked = new OptimizerService().Rank([nan, real], ProfitOnly, Now);

        Assert.Equal("REAL_PROFIT", ranked[0].Opportunity.ItemId);
        Assert.True(double.IsFinite(ranked[0].Score));
        Assert.Equal("NAN_PROFIT", ranked[1].Opportunity.ItemId);
        Assert.Equal(0d, ranked[1].Score);
    }

    // Finding 6: silver/hour +Inf vs 100 used to give the +Inf row a NaN score
    // ((inf-min)/(inf-min)), which sorted last. +Inf is the range maximum (best).
    [Fact]
    public void Finding6_PositiveInfinitySilverIsRankedHighest()
    {
        var infinite = Opp("INF_SILVER", 100, 5, double.PositiveInfinity);
        var real = Opp("REAL_SILVER", 100, 5, 100);

        var ranked = new OptimizerService().Rank([infinite, real], SilverOnly, Now);

        Assert.Equal("INF_SILVER", ranked[0].Opportunity.ItemId);
        Assert.Equal(1d, ranked[0].Score);
        Assert.True(double.IsFinite(ranked[1].Score));
        Assert.Equal("REAL_SILVER", ranked[1].Opportunity.ItemId);

        // Finite ordering and tie stability are unchanged: equal finite scores
        // keep their input order under OrderByDescending.
        var tie = new OptimizerService().Rank(
            [Opp("FIRST", 100, 5, 100), Opp("SECOND", 100, 5, 100)], SilverOnly, Now);
        Assert.Equal("FIRST", tie[0].Opportunity.ItemId);
        Assert.Equal("SECOND", tie[1].Opportunity.ItemId);
    }

    // Finding 7: Put(p2, 02:39:02) then Put(p3, 00:36:07) used to keep 00:36:07.
    [Fact]
    public async Task Finding7_OlderCacheWriteCannotOverwriteNewerRow()
    {
        await using var store = new MarketStore(":memory:");
        var newer = new DateTimeOffset(2026, 12, 18, 2, 39, 2, TimeSpan.Zero);
        var older = new DateTimeOffset(2026, 12, 18, 0, 36, 7, TimeSpan.Zero);

        await store.PutAsync("url", "newer-payload", newer, TimeSpan.FromMinutes(5));
        await store.PutAsync("url", "older-payload", older, TimeSpan.FromMinutes(5));

        var cached = await store.GetAsync("url");
        Assert.NotNull(cached);
        Assert.Equal("newer-payload", cached.Payload);
        Assert.Equal(newer, cached.FetchedAtUtc);
        Assert.Equal(newer, await store.GetFreshnessAsync("url"));
    }

    // Finding 8: a rejected older write must not extend the newer row's expiry.
    // The stale write carries a much longer TTL that would push expiry far into the
    // future and make a stale payload look fresh if any of its columns leaked through.
    [Fact]
    public async Task Finding8_RejectedStaleWriteCannotExtendExpiry()
    {
        await using var store = new MarketStore(":memory:");
        var newer = new DateTimeOffset(2026, 12, 18, 2, 39, 2, TimeSpan.Zero);
        var older = new DateTimeOffset(2026, 12, 18, 0, 36, 7, TimeSpan.Zero);
        var expectedExpiry = newer + TimeSpan.FromMinutes(5);

        await store.PutAsync("url", "newer-payload", newer, TimeSpan.FromMinutes(5));
        await store.PutAsync("url", "older-payload", older, TimeSpan.FromHours(48));

        var cached = await store.GetAsync("url");
        Assert.NotNull(cached);
        Assert.Equal("newer-payload", cached.Payload);
        Assert.Equal(newer, cached.FetchedAtUtc);
        Assert.Equal(expectedExpiry, cached.ExpiresAtUtc);
    }
}
