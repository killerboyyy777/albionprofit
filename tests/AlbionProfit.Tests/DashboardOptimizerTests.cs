using System.Reflection;
using System.Runtime.CompilerServices;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Findings 16 and 23 of the final audit round.
///
/// 16. The Dashboard listed doability-blocked rows that the Optimizer hides, so the
///     two tabs disagreed. Both now use the Optimizer's single visibility rule.
/// 23. First activation queued weights + presets + collect/rank in one dispatcher
///     turn (idle 161–182 ms, cold 280 ms on the measured machine). It now posts the
///     light setup and the collect/rank work as two separate turns, with the same
///     generation guards, so the tab paints before the expensive pass starts.
/// </summary>
[Collection("StaticAppServices")]
public sealed class DashboardOptimizerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("Repo root not found.");
        }
    }

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    private static void SetService(string name, object? value) =>
        typeof(AppServices).GetProperty(name)!.GetSetMethod(true)!.Invoke(null, [value]);

    private static void InvokePrivate(object target, string name) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(target, null);

    private static void SetAllRanked(OptimizerViewModel vm, params RankedOpportunity[] rows) =>
        typeof(OptimizerViewModel).GetProperty(nameof(OptimizerViewModel.AllRanked))!
            .GetSetMethod(true)!.Invoke(vm, [rows]);

    // The Optimizer constructor only subscribes to CharacterSwitched; an
    // uninitialized tracker is enough and keeps the fixture free of file I/O.
    private static CharacterSessionTracker NewTracker() =>
        (CharacterSessionTracker)RuntimeHelpers.GetUninitializedObject(typeof(CharacterSessionTracker));

    private static RankedOpportunity Row(string item, string module, string doabilityReason = "") =>
        new(new Opportunity(module, "flip", item, "Black Market", 1000, 10, 100, 1, 1, Now, 1),
            1, "ranked", doabilityReason);

    [Fact]
    public void DashboardAndOptimizerSurfaceTheSameRowsWithABlockedItem()
    {
        var previousSessions = AppServices.Sessions;
        var previousOptimizer = AppServices.OptimizerViewModel;
        SetService(nameof(AppServices.Sessions), NewTracker());
        try
        {
            var optimizer = new OptimizerViewModel();
            SetAllRanked(optimizer,
                Row("T4_CLOTH", "Flipper"),
                Row("T8_BOW", "Crafting", "Craft mastery not learned"),
                Row("T5_WOOD", "Flipper"));
            InvokePrivate(optimizer, "ApplyRowFilter");
            SetService(nameof(AppServices.OptimizerViewModel), optimizer);

            var dashboard = new DashboardViewModel();
            InvokePrivate(dashboard, "ApplyModuleFilter");

            var optimizerRows = optimizer.Rows.Select(entry => entry.Opportunity.ItemId).ToArray();
            var dashboardRows = dashboard.Rows.Select(entry => entry.Opportunity.ItemId).ToArray();

            // The blocked Crafting row is in AllRanked but hidden in both views.
            Assert.Equal(new[] { "T4_CLOTH", "T5_WOOD" }, optimizerRows);
            Assert.Equal(optimizerRows, dashboardRows);
            Assert.DoesNotContain("T8_BOW", dashboardRows);

            // The shared rule also applies inside a module filter: Crafting has
            // only the blocked row, so both views surface nothing for it.
            dashboard.FilterModule = "Crafting";
            Assert.Empty(dashboard.Rows);
            Assert.DoesNotContain(optimizer.Rows,
                entry => string.Equals(entry.Opportunity.Module, "Crafting", StringComparison.Ordinal));
        }
        finally
        {
            SetService(nameof(AppServices.OptimizerViewModel), previousOptimizer);
            SetService(nameof(AppServices.Sessions), previousSessions);
        }
    }

    [Fact]
    public void ActivationDeferredWorkIsSplitIntoTwoPostedGenerationGuardedPasses()
    {
        var source = Source("ViewModels", "OptimizerViewModel.cs");
        var activate = source.IndexOf("public void Activate()", StringComparison.Ordinal);
        Assert.True(activate >= 0, "Activate() not found.");

        var firstPass = source.IndexOf("private async Task InitializeAsync()", activate, StringComparison.Ordinal);
        Assert.True(firstPass > activate, "First deferred pass not found.");
        Assert.Contains("UiDispatch.BeginInvoke(() => _ = InitializeAsync());", source[activate..firstPass]);

        var secondPass = source.IndexOf("private async Task RankAfterActivationAsync(", firstPass, StringComparison.Ordinal);
        Assert.True(secondPass > firstPass, "Second deferred pass not found.");
        var firstPassBody = source[firstPass..secondPass];
        Assert.Contains("await ReloadWeightsAsync().ConfigureAwait(true);", firstPassBody);
        Assert.Contains("await RefreshPresetsAsync().ConfigureAwait(true);", firstPassBody);
        Assert.DoesNotContain("RecalculateAsync", firstPassBody);
        Assert.Contains("UiDispatch.BeginInvoke(() => _ = RankAfterActivationAsync(generation));", firstPassBody);
        Assert.Contains("IsCurrent(generation, _generation, _weightsLoaded)", firstPassBody);

        var eventAfter = source.IndexOf("public event PropertyChangedEventHandler?", secondPass, StringComparison.Ordinal);
        Assert.True(eventAfter > secondPass, "PropertyChanged declaration not found.");
        var secondPassBody = source[secondPass..eventAfter];
        Assert.Contains("IsCurrent(generation, _generation, _weightsLoaded)", secondPassBody);
        Assert.Contains("await RecalculateAsync().ConfigureAwait(true);", secondPassBody);

        // RecalculateAsync is the method that lands AllRanked, Rows and Status,
        // so awaiting it in the late pass keeps results and status correct.
        var recalculate = source.IndexOf("public async Task RecalculateAsync(bool force = false)",
            eventAfter, StringComparison.Ordinal);
        Assert.True(recalculate > eventAfter, "RecalculateAsync not found.");
        var recalculateBody = source[recalculate..];
        Assert.Contains("AllRanked = AppServices.Optimizer.Rank(", recalculateBody);
        Assert.Contains("ApplyRowFilter();", recalculateBody);
        Assert.Contains("Status = $\"{opportunities.Count} opportunities", recalculateBody);
    }
}
