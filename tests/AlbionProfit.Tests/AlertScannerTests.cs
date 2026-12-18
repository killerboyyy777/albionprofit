using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class AlertScannerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static Opportunity Opp(double profit = 5000, double roi = 20, string module = "Flipper") =>
        new(module, "flip", "T4_CLOTH", "Black Market", profit, roi, 2000, 1, 1, Start, 1,
            RequiredSilver: 1000, Origin: "Bridgewatch");

    private static DealScanner Scanner(FakeTimeSource time, IReadOnlyList<Opportunity> opportunities,
        AlertSettings settings, AlertCenter center, IReadOnlyList<WatchRule>? rules = null) =>
        new(time,
            _ => Task.FromResult<IReadOnlyList<Opportunity>>(opportunities),
            _ => new DoabilityVerdict(true, []),
            () => settings,
            _ => rules ?? [],
            center);

    [Fact]
    public async Task ScannerFiresOnlyWhenTheIntervalElapsed()
    {
        var time = new FakeTimeSource();
        var center = new AlertCenter();
        var settings = new AlertSettings { ScanIntervalSeconds = 60 };
        var scanner = Scanner(time, [Opp()], settings, center);

        await scanner.CheckAsync(Start);
        Assert.Equal(1, scanner.Scans);
        Assert.Single(center.Visible(Start));

        await scanner.CheckAsync(Start.AddSeconds(30));
        Assert.Equal(1, scanner.Scans);

        await scanner.CheckAsync(Start.AddMinutes(1));
        Assert.Equal(2, scanner.Scans);
    }

    [Fact]
    public void AlertsDedupUntilMaterialChangeAndSupportDismissSnooze()
    {
        var center = new AlertCenter();
        var first = center.Raise(Opp(), Start);
        var duplicate = center.Raise(Opp(profit: 5100), Start.AddMinutes(2));
        Assert.Same(first, duplicate);
        Assert.Single(center.Visible(Start.AddMinutes(2)));

        center.Raise(Opp(profit: 7000), Start.AddMinutes(3));
        var current = Assert.Single(center.Visible(Start.AddMinutes(3))); // replaced, not stacked
        Assert.NotEqual(first.Id, current.Id);

        center.Snooze(current.Id, Start.AddMinutes(20));
        Assert.Empty(center.Visible(Start.AddMinutes(5)));
        Assert.Single(center.Visible(Start.AddMinutes(21)));

        center.Dismiss(current.Id);
        Assert.Empty(center.Visible(Start.AddMinutes(21)));
    }

    [Fact]
    public async Task ThresholdsAndModuleTogglesFilterAlerts()
    {
        var time = new FakeTimeSource();
        var center = new AlertCenter();
        var settings = new AlertSettings { ScanIntervalSeconds = 1, MinProfit = 1000, MinRoi = 10 };
        settings.Flipper = false;
        var scanner = Scanner(time, [Opp(profit: 500, module: "Flipper"), Opp(profit: 2000, module: "Crafting")],
            settings, center);

        await scanner.CheckAsync(Start);
        Assert.Empty(center.Visible(Start)); // Flipper disabled, Crafting below 2000? see next assertion

        settings.Flipper = true;
        settings.Crafting = true;
        await scanner.CheckAsync(Start.AddMinutes(1));
        Assert.Single(center.Visible(Start.AddMinutes(1)));
    }

    [Fact]
    public void WatchlistRulesMatchItemQualityCityAndLimits()
    {
        var opportunity = Opp();
        Assert.True(WatchRuleMatcher.Matches(
            new WatchRule("Alice", "T4_CLOTH", 1, "Bridgewatch", 1500, 15), opportunity));
        Assert.False(WatchRuleMatcher.Matches(
            new WatchRule("Alice", "T4_CLOTH", 2, "Bridgewatch", 0, 0), opportunity));
        Assert.False(WatchRuleMatcher.Matches(
            new WatchRule("Alice", "T4_CLOTH", 1, "Caerleon", 0, 0), opportunity));
        Assert.False(WatchRuleMatcher.Matches(
            new WatchRule("Alice", "T4_CLOTH", 1, "", 500, 0), opportunity));
        Assert.False(WatchRuleMatcher.Matches(
            new WatchRule("Alice", "T4_CLOTH", 1, "", 0, 30), opportunity));
    }

    [Fact]
    public async Task WatchlistRulesPersistPerCharacter()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-watch-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new WatchlistStore(path))
            {
                await store.AddRuleAsync(new WatchRule("Alice", "T4_CLOTH", 1, "Bridgewatch", 900, 12));
                await store.AddRuleAsync(new WatchRule("Bob", "T5_BOW", 1, "Caerleon", 5000, 20));
            }
            await using var reopened = new WatchlistStore(path);
            Assert.Single(await reopened.ListRulesAsync("Alice"));
            Assert.Single(await reopened.ListRulesAsync("Bob"));
            Assert.True(await reopened.RemoveRuleAsync("Alice", "T4_CLOTH", 1, "Bridgewatch"));
            Assert.Empty(await reopened.ListRulesAsync("Alice"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
