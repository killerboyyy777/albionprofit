using System.Text.RegularExpressions;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Services;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Findings 4 and 5. Finding 4 is a deterministic source assertion over ProfileView.xaml
/// (building a WPF Application in-process would leave process-wide state that deadlocks
/// unrelated tests). Finding 5 drives AlertCenter's expiry pass directly so no real timer
/// tick or new Raise is involved.
/// </summary>
public sealed class AlertsSnoozeRefreshTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static Opportunity Opp(double profit = 5000, double roi = 20) =>
        new("Flipper", "flip", "T4_CLOTH", "Black Market", profit, roi, 2000, 1, 1, Start, 1,
            RequiredSilver: 1000, Origin: "Bridgewatch");

    // ---- Finding 4 -------------------------------------------------------------------------

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found.");
            return dir.FullName;
        }
    }

    private static string ProfileViewXaml =>
        File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Views/ProfileView.xaml"));

    private static string? TextBoxWithTag(string xaml, string tag)
    {
        foreach (Match match in Regex.Matches(xaml, @"<TextBox\b[^>]*>", RegexOptions.Singleline))
            if (match.Value.Contains($"Tag=\"{tag}\"", StringComparison.Ordinal))
                return match.Value;
        return null;
    }

    [Fact]
    public void Finding4_CityOverrideTextBoxesHaveDistinctNamesAndHintInToolTip()
    {
        const string buyTag = "Buy city override";
        const string sellTag = "Sell city override";
        const string hint = "Empty means the character's city.";

        var xaml = ProfileViewXaml;
        var buy = TextBoxWithTag(xaml, buyTag);
        var sell = TextBoxWithTag(xaml, sellTag);

        Assert.NotNull(buy);
        Assert.NotNull(sell);
        Assert.NotEqual(buyTag, sellTag);

        // The hint can no longer be fed to AutomationProperties.Name through Tag.
        Assert.DoesNotContain($"Tag=\"{hint}\"", xaml);
        // It moved to the tooltip on both city override boxes.
        Assert.Contains($"ToolTip=\"{hint}\"", buy!);
        Assert.Contains($"ToolTip=\"{hint}\"", sell!);
    }

    // ---- Finding 5 -------------------------------------------------------------------------

    [Fact]
    public void Finding5_ExpiredSnoozeFiresChangedOnceWithoutANewRaise()
    {
        using var alerts = new AlertCenter();
        var changes = 0;
        alerts.Changed += (_, _) => changes++;

        var alert = alerts.Raise(Opp(), Start);
        // Snooze to a time in the past relative to the real clock: no background timer
        // competes with the deterministic expiry pass below.
        alerts.Snooze(alert.Id, Start.AddMinutes(1));

        Assert.DoesNotContain(alerts.Visible(Start), a => a.Id == alert.Id);
        changes = 0;

        alerts.CheckSnoozeExpiry(Start.AddMinutes(2));

        Assert.Equal(1, changes);
        Assert.Contains(alerts.Visible(Start.AddMinutes(2)), a => a.Id == alert.Id);
        Assert.True(alert.VisibleAtLastScan);

        // A repeated pass over the now-visible alert must not re-announce it.
        changes = 0;
        alerts.CheckSnoozeExpiry(Start.AddMinutes(2));
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Finding5_ExpiryAnnouncedOnceWhetherFoundByRaiseOrExpiryPass()
    {
        using var alerts = new AlertCenter();
        var alert = alerts.Raise(Opp(), Start);
        alerts.Snooze(alert.Id, Start.AddMinutes(1));

        var changes = 0;
        alerts.Changed += (_, _) => changes++;

        // Raise's dedup scan observes the expiry first and announces the transition.
        alerts.Raise(Opp(), Start.AddMinutes(2));
        Assert.Equal(1, changes);
        // The expiry pass must not fire a second time for the same transition.
        alerts.CheckSnoozeExpiry(Start.AddMinutes(2));
        Assert.Equal(1, changes);
        Assert.Contains(alerts.Visible(Start.AddMinutes(2)), a => a.Id == alert.Id);
    }

    [Fact]
    public void Finding5_DismissedSnoozedAlertNeverFiresOnExpiry()
    {
        using var alerts = new AlertCenter();
        var alert = alerts.Raise(Opp(), Start);
        alerts.Snooze(alert.Id, Start.AddMinutes(1));
        alerts.Dismiss(alert.Id);

        var changes = 0;
        alerts.Changed += (_, _) => changes++;

        alerts.CheckSnoozeExpiry(Start.AddHours(1));

        Assert.Equal(0, changes);
        Assert.DoesNotContain(alerts.Visible(Start.AddHours(1)), a => a.Id == alert.Id);
    }
}
