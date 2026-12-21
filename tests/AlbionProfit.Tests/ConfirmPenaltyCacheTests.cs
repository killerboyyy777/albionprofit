using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Regression tests for two audit findings: a non-finite risk/effort must not earn the
/// "low risk"/"low effort" bonus in the optimizer, and an equal-timestamp cache write
/// must win (last-write-wins) while an older write is still rejected.
/// </summary>
public sealed class ConfirmPenaltyCacheTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static Opportunity Opp(string item, double risk, double effort) =>
        new("Flipper", "flip", item, "Black Market", 100, 10, 100, risk, effort, Now, 1);

    // Only the penalty weight is on, so the score is decided solely by that penalty
    // term; both rows share profit/ROI/silver/confidence/age. The NaN row is listed
    // FIRST so a tie would also put it first - the finite row must overtake it.
    [Fact]
    public void NaN_RiskRanksBelowFiniteRisk()
    {
        var nanRisk = Opp("NAN_RISK", double.NaN, 1);
        var finiteRisk = Opp("FINITE_RISK", 5, 1);

        var ranked = new OptimizerService().Rank([nanRisk, finiteRisk], new OptimizerWeights
        {
            SilverPerHour = 0, Roi = 0, AbsoluteProfit = 0, Risk = 1, Effort = 0, TopN = 10
        }, Now);

        Assert.Equal(2, ranked.Count);
        Assert.Equal("FINITE_RISK", ranked[0].Opportunity.ItemId);
        Assert.Equal("NAN_RISK", ranked[1].Opportunity.ItemId);
        Assert.True(ranked[0].Score > ranked[1].Score);
    }

    [Fact]
    public void NaN_EffortRanksBelowFiniteEffort()
    {
        var nanEffort = Opp("NAN_EFFORT", 1, double.NaN);
        var finiteEffort = Opp("FINITE_EFFORT", 1, 5);

        var ranked = new OptimizerService().Rank([nanEffort, finiteEffort], new OptimizerWeights
        {
            SilverPerHour = 0, Roi = 0, AbsoluteProfit = 0, Risk = 0, Effort = 1, TopN = 10
        }, Now);

        Assert.Equal(2, ranked.Count);
        Assert.Equal("FINITE_EFFORT", ranked[0].Opportunity.ItemId);
        Assert.Equal("NAN_EFFORT", ranked[1].Opportunity.ItemId);
        Assert.True(ranked[0].Score > ranked[1].Score);
    }

    [Fact]
    public async Task EqualFetchedAt_KeepsLastWrite_OlderWriteStillLoses()
    {
        await using var store = new MarketStore(":memory:");
        var fetched = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var ttl = TimeSpan.FromMinutes(5);

        await store.PutAsync("url", "first", fetched, ttl);
        await store.PutAsync("url", "second", fetched, ttl); // same instant -> last write wins

        Assert.Equal("second", (await store.GetAsync("url"))!.Payload);

        // A strictly older fetch time must still be rejected.
        await store.PutAsync("url", "older", fetched - TimeSpan.FromMinutes(1), ttl);

        Assert.Equal("second", (await store.GetAsync("url"))!.Payload);
        Assert.Equal(fetched, await store.GetFreshnessAsync("url"));
    }
}
