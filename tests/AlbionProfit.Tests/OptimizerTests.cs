using AlbionProfit.App.Calc;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class OptimizerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static Opportunity Opp(string module, string item, double profit, double roi, double silver,
        double risk = 1, double effort = 1, double confidence = 1, DateTimeOffset? asOf = null) =>
        new(module, "kind", item, "Black Market", profit, roi, silver, risk, effort, asOf ?? Now, confidence);

    [Fact]
    public void WeightsChangeTheRanking()
    {
        var fast = Opp("Flipper", "T4_CLOTH", 100, 5, 1000);
        var fat = Opp("Crafting", "T5_BOW", 10000, 20, 10);
        var service = new OptimizerService();

        var bySpeed = service.Rank([fast, fat], new OptimizerWeights
        {
            SilverPerHour = 1, Roi = 0, AbsoluteProfit = 0, Risk = 0, Effort = 0
        }, Now);
        Assert.Equal("T4_CLOTH", bySpeed[0].Opportunity.ItemId);

        var byProfit = service.Rank([fast, fat], new OptimizerWeights
        {
            SilverPerHour = 0, Roi = 0, AbsoluteProfit = 1, Risk = 0, Effort = 0
        }, Now);
        Assert.Equal("T5_BOW", byProfit[0].Opportunity.ItemId);
    }

    [Fact]
    public void NormalizationPreventsLargeRawUnitsFromDominating()
    {
        var hugeProfit = Opp("Crafting", "T8_BOW", 1_000_000, 1, 1);
        var fastSmall = Opp("Flipper", "T4_CLOTH", 10, 1, 500);
        var service = new OptimizerService();

        var ranked = service.Rank([hugeProfit, fastSmall], new OptimizerWeights
        {
            SilverPerHour = 1, Roi = 0, AbsoluteProfit = 0, Risk = 0, Effort = 0
        }, Now);

        Assert.Equal("T4_CLOTH", ranked[0].Opportunity.ItemId);
    }

    [Fact]
    public void RiskAndEffortArePenalties()
    {
        var risky = Opp("Transport", "T4_CLOTH", 100, 10, 100, risk: 10, effort: 10);
        var safe = Opp("Flipper", "T5_CLOTH", 100, 10, 100, risk: 0, effort: 0);
        var ranked = new OptimizerService().Rank([risky, safe], new OptimizerWeights
        {
            SilverPerHour = 0, Roi = 0, AbsoluteProfit = 0, Risk = 1, Effort = 1
        }, Now);

        Assert.Equal("T5_CLOTH", ranked[0].Opportunity.ItemId);
    }

    [Fact]
    public void ProfileCapsFilterOpportunities()
    {
        var allowed = Opp("Flipper", "T4_CLOTH", 100, 10, 100);
        var capped = Opp("Crafting", "T8_BOW", 5000, 50, 500);
        var service = new OptimizerService(itemId => itemId == "T4_CLOTH");

        var ranked = service.Rank([allowed, capped], new OptimizerWeights(), Now);

        Assert.Single(ranked);
        Assert.Equal("T4_CLOTH", ranked[0].Opportunity.ItemId);
    }

    [Fact]
    public void ConfidenceAndAgeReduceScore()
    {
        var fresh = Opp("Flipper", "T4_CLOTH", 100, 10, 100, confidence: 1);
        var stale = Opp("Flipper", "T5_CLOTH", 100, 10, 100, confidence: 1,
            asOf: Now - TimeSpan.FromHours(48));
        var ranked = new OptimizerService().Rank([fresh, stale], new OptimizerWeights(), Now);

        var freshScore = ranked.Single(entry => entry.Opportunity.ItemId == "T4_CLOTH").Score;
        var staleScore = ranked.Single(entry => entry.Opportunity.ItemId == "T5_CLOTH").Score;
        Assert.True(freshScore > staleScore);
    }

    [Fact]
    public async Task WeightsPersistPerCharacterAndPresetsAreSaved()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-optimizer-{Guid.NewGuid():N}.db");
        try
        {
            var alice = new OptimizerWeights { SilverPerHour = 0.9, Roi = 0.1, TopN = 5 };
            var bob = new OptimizerWeights { SilverPerHour = 0.1, Roi = 0.9, TopN = 30 };
            await using (var store = new OptimizerStore(path))
            {
                await store.SaveAsync("europe", "Alice", alice);
                await store.SaveAsync("europe", "Bob", bob);
                await store.SavePresetAsync("Speed", alice);
            }

            await using var reopened = new OptimizerStore(path);
            Assert.Equal(0.9, (await reopened.LoadAsync("europe", "Alice")).SilverPerHour);
            Assert.Equal(0.1, (await reopened.LoadAsync("europe", "Bob")).SilverPerHour);
            var presets = await reopened.ListPresetsAsync();
            var preset = Assert.Single(presets);
            Assert.Equal("Speed", preset.Name);
            Assert.Equal(5, preset.Weights.TopN);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
