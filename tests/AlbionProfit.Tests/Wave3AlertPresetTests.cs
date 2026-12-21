using System.Collections.Specialized;
using System.Reflection;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

[Collection("StaticAppServices")]
public sealed class Wave3AlertPresetTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static Opportunity Opp(double profit = 5000, string module = "Flipper",
        string itemId = "T4_CLOTH", string target = "Black Market") =>
        new(module, "flip", itemId, target, profit, 20, 2000, 1, 1, Start, 1,
            RequiredSilver: 1000, Origin: "Bridgewatch");

    [Fact]
    public void DismissalForOneCharacterDoesNotSuppressAnother()
    {
        var center = new AlertCenter();
        var alice = center.Raise(Opp(), Start, "Alice");
        center.Dismiss(alice.Id);
        Assert.Empty(center.Visible(Start));

        var bob = center.Raise(Opp(), Start, "Bob");
        Assert.Single(center.Visible(Start));
        Assert.Equal("Bob", bob.Character);
        Assert.NotEqual(alice.Fingerprint, bob.Fingerprint);

        // Re-scanning Alice's deal stays suppressed; Bob's remains visible.
        center.Raise(Opp(), Start, "Alice");
        Assert.Single(center.Visible(Start));
    }

    [Fact]
    public void DismissedAlertSurvivesNewestEviction()
    {
        var center = new AlertCenter();
        var dismissed = center.Raise(Opp(), Start, "Alice");
        center.Dismiss(dismissed.Id);
        Assert.Empty(center.Visible(Start));

        // Push the dismissed record out of the 100-newest list.
        for (var i = 0; i < 120; i++)
            center.Raise(Opp(itemId: $"ITEM_{i}"), Start, "Alice");
        Assert.DoesNotContain(center.Snapshot(), alert => alert.Id == dismissed.Id);

        var re = center.Raise(Opp(), Start, "Alice");
        Assert.Equal(dismissed.Id, re.Id); // not a brand new alert
        Assert.DoesNotContain(center.Visible(Start), alert => alert.ItemId == "T4_CLOTH");
    }

    [Fact]
    public void MaterialProfitMovePreservesSnooze()
    {
        var center = new AlertCenter();
        var until = Start.AddHours(2);
        var first = center.Raise(Opp(profit: 5000), Start, "Alice");
        center.Snooze(first.Id, until);
        Assert.Empty(center.Visible(Start.AddMinutes(30)));

        var moved = center.Raise(Opp(profit: 7000), Start.AddMinutes(30), "Alice");
        Assert.NotEqual(first.Id, moved.Id);
        Assert.Equal(until, moved.SnoozedUntil);
        Assert.Empty(center.Visible(Start.AddMinutes(30)));
        Assert.Single(center.Visible(until.AddMinutes(1)));
    }

    [Fact]
    public async Task PresetNameSurvivesPresetListRefresh()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-preset-refresh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new OptimizerStore(Path.Combine(root, "optimizer.db"));
            await store.SavePresetAsync("Balanced", new OptimizerWeights());
            await store.SavePresetAsync("Aggressive", new OptimizerWeights { Roi = 0.5 });
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var state = await profiles.LoadStateAsync();
            var profileViewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileViewModel, journal, () => { });

            var previousStore = AppServices.OptimizerStore;
            var previousSessions = AppServices.Sessions;
            SetService(nameof(AppServices.OptimizerStore), store);
            SetService(nameof(AppServices.Sessions), tracker);
            try
            {
                var vm = new OptimizerViewModel();
                Assert.Equal("Balanced", vm.PresetName);

                // Mimic the TwoWay binding: clearing the ComboBox items pushes null
                // into PresetName, and repopulating can auto-select an item.
                vm.Presets.CollectionChanged += (_, args) =>
                {
                    if (args.Action == NotifyCollectionChangedAction.Reset)
                        vm.PresetName = null!;
                    else if (args.Action == NotifyCollectionChangedAction.Add && args.NewItems is { Count: > 0 })
                        vm.PresetName = (string) args.NewItems[0]!;
                };

                await vm.RefreshPresetsAsync();

                Assert.Equal("Balanced", vm.PresetName);
                Assert.Equal(new[] { "Aggressive", "Balanced" }, vm.Presets);
                // Neither the null nor the auto-selection may queue a preset load.
                Assert.Null(PendingPreset(vm));
            }
            finally
            {
                SetService(nameof(AppServices.OptimizerStore), previousStore);
                SetService(nameof(AppServices.Sessions), previousSessions);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void SetService(string name, object? value) =>
        typeof(AppServices).GetProperty(name)!.GetSetMethod(true)!.Invoke(null, [value]);

    private static string? PendingPreset(OptimizerViewModel vm) =>
        (string?) typeof(OptimizerViewModel)
            .GetField("_pendingPreset", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(vm);
}
