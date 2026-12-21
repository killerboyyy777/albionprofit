using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Data;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Wave-9 UI findings: the journal's first load, the profile doability gate, the
/// header character selector and watchlist pluralisation. Service-locator-backed view
/// models are asserted against source where a real WPF dispatcher is unavailable.
/// </summary>
public sealed class Wave9UiTests
{
    private static readonly PropertyInfo LastErrorProperty =
        typeof(CaptureLog).GetProperty(nameof(CaptureLog.LastError))!;

    private static string? LastError => (string?)LastErrorProperty.GetValue(null);

    private static void ClearLastError() => LastErrorProperty.GetSetMethod(true)!.Invoke(null, [null]);

    private static void SetService(string name, object? value) =>
        typeof(AppServices).GetProperty(name)!.GetSetMethod(true)!.Invoke(null, [value]);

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

    private static string Read(string relativePath) => File.ReadAllText(Path.Combine(RepoRoot, relativePath));

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(5);
        }
        return condition();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 400 && !condition(); attempt++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    /// <summary>
    /// The test host has no WPF dispatcher, so UiDispatch.Invoke runs inline on the
    /// thread-pool continuation. Build the VM without the constructor's dispatcher-bound
    /// CollectionView and attach a view over a separate list; ResetWith then cannot be
    /// observed from the wrong thread.
    /// </summary>
    private static JournalViewModel NewHeadlessJournalViewModel()
    {
        var vm = (JournalViewModel)RuntimeHelpers.GetUninitializedObject(typeof(JournalViewModel));
        void Set(string field, object? value) => vm.GetType()
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .SetValue(vm, value);
        Set("<Rows>k__BackingField", new ResettableCollection<JournalDetail>());
        Set("<RowsView>k__BackingField", CollectionViewSource.GetDefaultView(new List<JournalDetail>()));
        Set("_period", JournalPeriod.All);
        Set("_character", "All characters");
        Set("_status", "Journal entries across characters and periods.");
        Set("_visiblePages", 1);
        Set("_summary", new JournalSummary(0, 0, 0, "", 0));
        return vm;
    }

    // ---- Finding 8: the first journal load is retried, logged and never claims "no entries" early ----

    [Fact]
    public async Task InitialLoadRetriesTransientFailureAndShowsStoredRows()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave9-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new JournalStore(":memory:");
            var ready = new JournalService(store);
            await ready.AddAsync(new JournalEntryInput(
                "trade", DateTimeOffset.UtcNow, "Alice", "s1", "T4_CLOTH", 1, 42, 40, "stored"));

            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice", WalletSilver = 100 });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileVm, ready, () => { });
            await tracker.StartWithCharacterAsync("Alice");

            // A disposed store makes the first read fail, as an opening store can on a fresh launch.
            var brokenStore = new JournalStore(":memory:");
            await brokenStore.DisposeAsync();
            var failing = new JournalService(brokenStore);

            var previousState = AppServices.ProfileState;
            var previousSessions = AppServices.Sessions;
            var previousJournal = AppServices.JournalService;
            ClearLastError();
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), tracker);
            SetService(nameof(AppServices.JournalService), failing);
            try
            {
                var vm = NewHeadlessJournalViewModel();
                var load = vm.ActivateInitialLoadAsync();

                Assert.True(await WaitUntilAsync(
                    () => LastError?.Contains("JournalViewModel:", StringComparison.Ordinal) == true, 3000));
                Assert.False(vm.ShowEmptyState); // failure must not show the "no entries" invitation
                Assert.Empty(vm.Rows);

                // Service becomes ready before attempt two: the retry must pick up the stored row.
                SetService(nameof(AppServices.JournalService), ready);
                await load.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(vm.IsInitialLoadPending);
                Assert.Single(vm.Rows);
                Assert.Equal(1, vm.Summary.Count);
                Assert.False(vm.ShowEmptyState);
                Assert.Contains("1 entries", vm.Status);
                Assert.False(vm.StatusIsError);
            }
            finally
            {
                SetService(nameof(AppServices.ProfileState), previousState);
                SetService(nameof(AppServices.Sessions), previousSessions);
                SetService(nameof(AppServices.JournalService), previousJournal);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task InitialLoadFailureIsLoggedAndSurfacedInsteadOfClaimingNoEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave9-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new JournalStore(":memory:");
            var ready = new JournalService(store);
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice", WalletSilver = 100 });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileVm, ready, () => { });
            await tracker.StartWithCharacterAsync("Alice");

            var brokenStore = new JournalStore(":memory:");
            await brokenStore.DisposeAsync();
            var failing = new JournalService(brokenStore);

            var previousState = AppServices.ProfileState;
            var previousSessions = AppServices.Sessions;
            var previousJournal = AppServices.JournalService;
            ClearLastError();
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), tracker);
            SetService(nameof(AppServices.JournalService), failing);
            try
            {
                var vm = NewHeadlessJournalViewModel();
                await vm.ActivateInitialLoadAsync().WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(vm.IsInitialLoadPending);
                Assert.Contains("JournalViewModel:", LastError); // CaptureLog.WriteError was used
                Assert.True(vm.StatusIsError);
                Assert.Contains("Could not load journal entries", vm.Status);
                Assert.Contains("Refresh", vm.Status);
                Assert.False(vm.ShowEmptyState);
                Assert.Empty(vm.Rows);
            }
            finally
            {
                SetService(nameof(AppServices.ProfileState), previousState);
                SetService(nameof(AppServices.Sessions), previousSessions);
                SetService(nameof(AppServices.JournalService), previousJournal);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task EmptyStateAppearsOnlyAfterASuccessfulLoadWithNoRows()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave9-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new JournalStore(":memory:");
            var ready = new JournalService(store);
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileVm, ready, () => { });
            await tracker.StartWithCharacterAsync("Alice");

            var previousState = AppServices.ProfileState;
            var previousSessions = AppServices.Sessions;
            var previousJournal = AppServices.JournalService;
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), tracker);
            SetService(nameof(AppServices.JournalService), ready);
            try
            {
                var vm = NewHeadlessJournalViewModel();
                Assert.False(vm.ShowEmptyState); // nothing loaded yet
                await vm.ActivateInitialLoadAsync().WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Empty(vm.Rows);
                Assert.Equal(0, vm.Summary.Count);
                Assert.True(vm.ShowEmptyState); // genuinely no rows
                Assert.Contains("0 entries", vm.Status);
                Assert.False(vm.StatusIsError);
            }
            finally
            {
                SetService(nameof(AppServices.ProfileState), previousState);
                SetService(nameof(AppServices.Sessions), previousSessions);
                SetService(nameof(AppServices.JournalService), previousJournal);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void FirstLoadWiringUsesBoundedRetriesAndLogsFailures()
    {
        var source = Read("src/AlbionProfit.App/ViewModels/JournalViewModel.cs");
        Assert.Contains("_ = ActivateInitialLoadAsync();", source);
        Assert.Contains("internal const int InitialLoadMaxAttempts = 3;", source);
        Assert.Contains("CaptureLog.WriteError(typeof(JournalViewModel), exception)", source);
        Assert.Contains("SetStatusError($\"Could not load journal entries", source);
        Assert.Contains("IsInitialLoadPending = true;", source);
        Assert.Contains("ShowEmptyState = false;", source);
        Assert.Contains("ShowEmptyState = Rows.Count == 0;", source);
    }

    // ---- Finding 9: "Only show what I can do" drives the doability filter gate ----

    [Fact]
    public async Task OnlyShowWhatICanDoOpensTheDoabilityGate()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave9-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            var character = new CharacterProfile { Name = "Alice", WalletSilver = 10 };
            var state = new ProfileState(
                new AccountSettings(), new ObservableCollection<CharacterProfile> { character }, character);
            var vm = new ProfileViewModel(profiles, state);

            var opportunity = new Opportunity("Flipper", "flip", "T4_CLOTH", "Bridgewatch",
                100, 1, 1, 0, 0, DateTimeOffset.UtcNow, 1, RequiredSilver: 500);
            var doability = new DoabilityService();

            Assert.False(vm.OnlyShowWhatICanDo);
            Assert.True(doability.Evaluate(opportunity, character, character.Filters).Allowed); // gate off

            vm.OnlyShowWhatICanDo = true;
            Assert.True(character.Filters.Master);
            Assert.True(character.Filters.Affordability);
            Assert.True(character.OnlyAffordable);
            Assert.True(vm.OnlyShowWhatICanDo);

            // Callers pass profile.Filters, so Evaluate must now block the costly flip.
            var verdict = doability.Evaluate(opportunity, character, character.Filters);
            Assert.False(verdict.Allowed);
            Assert.Contains("Not affordable", verdict.Reasons);

            vm.OnlyShowWhatICanDo = false;
            Assert.False(character.Filters.Master);
            Assert.True(doability.Evaluate(opportunity, character, character.Filters).Allowed);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ProfileCheckboxAndGateAreWiredWithoutRemovingOtherSwitches()
    {
        var xaml = Read("src/AlbionProfit.App/Views/ProfileView.xaml");
        Assert.Contains("IsChecked=\"{Binding OnlyShowWhatICanDo}\"", xaml);
        Assert.DoesNotContain("IsChecked=\"{Binding ActiveCharacter.OnlyAffordable}\"", xaml);
        foreach (var binding in new[]
        {
            "Account.Premium", "ActiveCharacter.Premium", "ActiveCharacter.Filters.Master",
            "ActiveCharacter.Filters.Affordability", "ActiveCharacter.Filters.CraftMastery",
            "ActiveCharacter.Filters.RefineMastery", "ActiveCharacter.Filters.MaterialsVsMoney",
            "ActiveCharacter.Filters.CarryWeight", "ActiveCharacter.Filters.IslandSize",
            "ActiveCharacter.Filters.LaborerSlots"
        })
            Assert.Contains($"IsChecked=\"{{Binding {binding}}}\"", xaml);

        var source = Read("src/AlbionProfit.App/Profile/ProfileViewModel.cs");
        Assert.Contains("character.Filters.Master = value;", source);
        Assert.Contains("character.OnlyAffordable = value;", source);
    }

    // ---- Finding 11: header character selector shows the character name ----

    [Fact]
    public void HeaderCharacterComboUsesAnExplicitNameTemplate()
    {
        var xaml = Read("src/AlbionProfit.App/Views/MainWindow.xaml");
        var start = xaml.IndexOf("ItemsSource=\"{Binding Characters}\"", StringComparison.Ordinal);
        Assert.True(start > 0, "header character ComboBox not found");
        var combo = xaml.Substring(start, Math.Min(600, xaml.Length - start));
        Assert.Contains("<ComboBox.ItemTemplate>", combo);
        Assert.Contains("<TextBlock Text=\"{Binding Name}\" />", combo);
        Assert.DoesNotContain("DisplayMemberPath", combo);
    }

    // ---- Finding 13: the watchlist rule count is pluralised ----

    [Fact]
    public void RuleCountUsesSingularForOneRule()
    {
        Assert.Equal("1 rule", WatchlistViewModel.RuleCount(1));
        Assert.Equal("2 rules", WatchlistViewModel.RuleCount(2));
        Assert.Equal("0 rules", WatchlistViewModel.RuleCount(0));
    }

    [Fact]
    public void WatchlistStatusUsesThePluralisedCount()
    {
        var source = Read("src/AlbionProfit.App/ViewModels/WatchlistViewModel.cs");
        Assert.Contains("$\"{RuleCount(Rules.Count)} for {character}\"", source);
        Assert.DoesNotContain("$\"{Rules.Count} rules for {character}\"", source);
    }
}
