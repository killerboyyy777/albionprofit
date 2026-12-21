using System.Reflection;
using System.Runtime.CompilerServices;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 6: the Dashboard used a hard-coded Take(20) while the Optimizer ranks
/// with Weights.TopN. Both tabs now use the same row cap. When the weights are
/// unavailable or TopN is non-positive, the Dashboard falls back to 20 rows.
/// The doability and module filters are unchanged by the cap.
/// </summary>
[Collection("StaticAppServices")]
public sealed class AlertsDashboardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static void SetService(string name, object? value) =>
        typeof(AppServices).GetProperty(name)!.GetSetMethod(true)!.Invoke(null, [value]);

    private static void SetAllRanked(OptimizerViewModel vm, params RankedOpportunity[] rows) =>
        typeof(OptimizerViewModel).GetProperty(nameof(OptimizerViewModel.AllRanked))!
            .GetSetMethod(true)!.Invoke(vm, [rows]);

    private static void InvokeApplyModuleFilter(DashboardViewModel vm) =>
        typeof(DashboardViewModel).GetMethod("ApplyModuleFilter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, null);

    // The Optimizer constructor only subscribes to CharacterSwitched; an
    // uninitialized tracker is enough and keeps the fixture free of file I/O.
    private static CharacterSessionTracker NewTracker() =>
        (CharacterSessionTracker)RuntimeHelpers.GetUninitializedObject(typeof(CharacterSessionTracker));

    private static RankedOpportunity Row(int index, string module = "Flipper", string doabilityReason = "") =>
        new(new Opportunity(module, "flip", $"T4_ITEM_{index:D3}", "Black Market", 1000, 10, 100, 1, 1, Now, 1),
            1, "ranked", doabilityReason);

    /// <summary>Installs a shared optimizer/dashboard pair and always restores static state.</summary>
    private static void WithOptimizer(
        RankedOpportunity[] rows,
        Action<OptimizerViewModel, DashboardViewModel> action,
        bool initializeWeights = true)
    {
        var previousSessions = AppServices.Sessions;
        var previousOptimizer = AppServices.OptimizerViewModel;
        SetService(nameof(AppServices.Sessions), NewTracker());
        try
        {
            // An uninitialized VM has no Weights object, which exercises the
            // "weights unavailable" fallback without any reflection hackery.
            var optimizer = initializeWeights
                ? new OptimizerViewModel()
                : (OptimizerViewModel)RuntimeHelpers.GetUninitializedObject(typeof(OptimizerViewModel));
            SetAllRanked(optimizer, rows);
            SetService(nameof(AppServices.OptimizerViewModel), optimizer);

            action(optimizer, new DashboardViewModel());
        }
        finally
        {
            SetService(nameof(AppServices.OptimizerViewModel), previousOptimizer);
            SetService(nameof(AppServices.Sessions), previousSessions);
        }
    }

    [Fact]
    public void DashboardRowCountFollowsOptimizerTopN()
    {
        WithOptimizer(Enumerable.Range(0, 60).Select(index => Row(index)).ToArray(),
            (optimizer, dashboard) =>
            {
                optimizer.Weights.TopN = 3;
                InvokeApplyModuleFilter(dashboard);
                Assert.Equal(3, dashboard.Rows.Count);

                optimizer.Weights.TopN = 50;
                InvokeApplyModuleFilter(dashboard);
                Assert.Equal(50, dashboard.Rows.Count);

                // Never show more than the ranked set actually contains.
                optimizer.Weights.TopN = 100;
                InvokeApplyModuleFilter(dashboard);
                Assert.Equal(60, dashboard.Rows.Count);
            });
    }

    [Fact]
    public void NonPositiveTopNFallsBackToTwenty()
    {
        WithOptimizer(Enumerable.Range(0, 60).Select(index => Row(index)).ToArray(),
            (optimizer, dashboard) =>
            {
                foreach (var invalid in new[] { 0, -1, int.MinValue })
                {
                    optimizer.Weights.TopN = invalid;
                    InvokeApplyModuleFilter(dashboard);
                    Assert.Equal(20, dashboard.Rows.Count);
                }
            });
    }

    [Fact]
    public void MissingWeightsFallBackToTwenty()
    {
        WithOptimizer(Enumerable.Range(0, 60).Select(index => Row(index)).ToArray(),
            (_, dashboard) =>
            {
                InvokeApplyModuleFilter(dashboard);
                Assert.Equal(20, dashboard.Rows.Count);
            }, initializeWeights: false);
    }

    [Fact]
    public void RowCapChangeKeepsDoabilityAndModuleFilters()
    {
        var rows = Enumerable.Range(0, 60)
            .Select(index => index % 2 == 0
                ? Row(index, "Crafting", "Craft mastery not learned")
                : Row(index, "Flipper"))
            .ToArray();
        WithOptimizer(rows, (optimizer, dashboard) =>
        {
            optimizer.Weights.TopN = 100;
            InvokeApplyModuleFilter(dashboard);

            // All Crafting rows are doability-blocked, so only 30 Flipper rows show.
            Assert.Equal(30, dashboard.Rows.Count);
            Assert.All(dashboard.Rows, entry =>
            {
                Assert.Equal("Flipper", entry.Opportunity.Module);
                Assert.Equal("", entry.DoabilityReason);
            });

            // The module filter still hides the blocked Crafting rows under a large cap.
            dashboard.FilterModule = "Crafting";
            Assert.Empty(dashboard.Rows);
        });
    }
}
