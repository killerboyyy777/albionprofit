using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Data;

using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// P3 findings 18–21: measured first-activation stalls with no capability loss.
///
/// Before / after (dispatcher time on the measured machine):
///   18. Journal first open      303–353 ms  ->  &lt;= 100 rows per dispatcher turn.
///   19. Storage first activation 300–440 ms  ->  same chunked fill.
///   20. Loot first activation    353–404 ms  ->  rows and player totals chunked separately.
///   21. Optimizer first tab      194–336 ms  ->  tab renders, recalculate starts next turn.
///
/// Every test asserts that the final rows, summaries and totals are unchanged, and
/// either observes the batch boundaries directly or asserts the wiring in source
/// (the test host has no WPF dispatcher to measure paint turns).
/// </summary>
[Collection("StaticAppServices")]
public sealed class Wave2UiPerfTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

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

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(5);
        }
        return condition();
    }

    /// <summary>
    /// The test host has no WPF dispatcher, so build the journal VM without its
    /// dispatcher-bound collection view and attach a view over a separate list.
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

    private static CharacterSessionTracker StartTracker(ProfileStore profiles, ProfileViewModel profileVm,
        JournalService journal)
    {
        var tracker = new CharacterSessionTracker(profiles, profileVm, journal, () => { });
        tracker.StartWithCharacterAsync("Alice").GetAwaiter().GetResult();
        return tracker;
    }

    // ---- 18: observable batching and identical final rows ----

    [Fact]
    public async Task GridRowChunkerKeepsEveryRowInOrderAndReportsBatchBoundaries()
    {
        // Before: 500 rows in one ResetWith blocked first open 303–353 ms.
        // After: 100 rows per turn with a yield between batches; same final collection.
        var source = Enumerable.Range(0, 500).Select(i => $"row-{i}").ToArray();
        var rows = new ResettableCollection<string>();
        var observed = new List<int>();

        await GridRowChunker.ApplyAsync(
            rows, source,
            count => { observed.Add(count); return Task.CompletedTask; },
            () => true);

        Assert.Equal(source, rows);
        Assert.Equal(500, rows.Count);
        Assert.Equal(new[] { 100, 200, 300, 400, 500 }, observed);
    }

    [Fact]
    public async Task JournalActivationAfterChunkingKeepsAllRowsSummaryAndStatus()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            for (var i = 0; i < 500; i++)
                await service.AddAsync(new JournalEntryInput(
                    "manual", Now.AddSeconds(i), "Alice", "s1", $"T4_ITEM_{i}", 1, i + 1, 0, "note"));

            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = StartTracker(profiles, profileVm, service);

            var previousState = AppServices.ProfileState;
            var previousSessions = AppServices.Sessions;
            var previousJournal = AppServices.JournalService;
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), tracker);
            SetService(nameof(AppServices.JournalService), service);
            try
            {
                var vm = NewHeadlessJournalViewModel();
                await vm.ActivateInitialLoadAsync().WaitAsync(TimeSpan.FromSeconds(20));

                var filter = new JournalFilter(JournalPeriod.All, "all");
                var expectedRows = await service.QueryAsync(filter);
                var expectedSummary = await service.SummaryAsync(filter);
                Assert.Equal(expectedRows, vm.Rows);
                Assert.Equal(500, vm.Rows.Count);
                Assert.Equal(expectedSummary, vm.Summary);
                Assert.Equal(expectedSummary.Count, vm.Summary.Count);
                Assert.Contains("500 entries", vm.Status);
                // A full 500-row page still reports HasMore (there may be another page).
                Assert.Equal(expectedRows.Count >= vm.VisibleLimit, vm.HasMore);
                Assert.False(vm.ShowEmptyState);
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
    public void JournalRefreshFillsGridInHundredRowBatches()
    {
        var source = Source("ViewModels", "JournalViewModel.cs");
        Assert.Contains("internal const int BatchSize = 100;", source);
        Assert.Contains("await GridRowChunker.ApplyAsync(", source);
        Assert.Contains("Rows, rows, GridRowChunker.YieldToDispatcherAsync,", source);
        Assert.Contains("Application.Current is null ? Task.CompletedTask : YieldCoreAsync();", source);
        Assert.Contains("private static async Task YieldCoreAsync() => await Task.Yield();", source);
        Assert.DoesNotContain("Rows.ResetWith(rows);", source);
    }

    // ---- 19: storage history rows chunked, full-set totals unchanged ----

    [Fact]
    public async Task StorageActivationAfterChunkingKeepsAllRowsAndTotals()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            for (var i = 0; i < 500; i++)
                await history.AddStorageAsync(new StorageChange(
                    "Alice", "s1", Now.AddSeconds(i), "BP", "Bridgewatch", $"T4_ITEM_{i % 20}", 1, i + 1));
            var expectedRows = await history.QueryStorageAsync("Alice");
            var expectedTotals = await history.GetStorageTotalsAsync("Alice");

            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            await using var journal = new JournalStore(":memory:");
            using var tracker = StartTracker(profiles, profileVm, new JournalService(journal));

            var previousHistory = AppServices.History;
            var previousSessions = AppServices.Sessions;
            SetService(nameof(AppServices.History), history);
            SetService(nameof(AppServices.Sessions), tracker);
            try
            {
                var vm = new StorageHistoryViewModel();
                vm.Activate();
                var ready = await WaitForAsync(() => vm.Rows.Count == expectedRows.Count, 10_000);
                Assert.True(ready, $"rows={vm.Rows.Count}/{expectedRows.Count}, status={vm.Status}");
                Assert.Equal(expectedRows, vm.Rows);
                Assert.Equal(
                    $"Changes: {expectedTotals.Changes} | Balance: {StorageHistoryViewModel.FormatBalance(expectedTotals.LatestBalance)} | Period: All time",
                    vm.Status);
            }
            finally
            {
                SetService(nameof(AppServices.History), previousHistory);
                SetService(nameof(AppServices.Sessions), previousSessions);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void StorageRefreshChunksRowsAndKeepsFullSetTotals()
    {
        var source = Source("ViewModels", "StorageHistoryViewModel.cs");
        Assert.Contains("private int _refreshGeneration;", source);
        Assert.Contains("await GridRowChunker.ApplyAsync(", source);
        Assert.Contains("Rows, rows, GridRowChunker.YieldToDispatcherAsync,", source);
        // The aggregate still describes the whole filtered set, not the chunked grid.
        Assert.Contains("GetStorageTotalsAsync(character, container, city, item)", source);
        Assert.Contains("Changes: {totals.Changes} | Balance: {FormatBalance(totals.LatestBalance)}", source);
    }

    // ---- 20: loot rows and player totals chunked in separate passes ----

    [Fact]
    public async Task PlayerTotalsChunkKeepsEveryEntryAndReportsBoundaries()
    {
        var source = Enumerable.Range(0, 250)
            .Select(i => new PlayerTotal($"P{i}", i, i * 1.5))
            .ToArray();
        var players = new ObservableCollection<PlayerTotal>();
        var observed = new List<int>();

        await GridRowChunker.ApplyAsync(
            players, source,
            count => { observed.Add(count); return Task.CompletedTask; },
            () => true);

        Assert.Equal(source, players);
        Assert.Equal(250, players.Count);
        Assert.Equal(new[] { 100, 200, 250 }, observed);
    }

    [Fact]
    public async Task LootActivationAfterChunkingKeepsRowsPlayersAndTotals()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            for (var i = 0; i < 500; i++)
                await events.AddLootAsync(new LootEvent(
                    "Alice", "s1", Now.AddSeconds(i), $"T4_ITEM_{i % 20}", 1,
                    $"P{i % 7}", "guild", "alliance", "victim", "vg", "va",
                    false, i + 0.5), $"fp-{i}");
            var expectedRows = await events.QueryLootsAsync("Alice");
            var expectedTotals = await events.GetLootTotalsAsync("Alice");
            var expectedPlayers = (await events.QueryLootPlayerAggregatesAsync("Alice"))
                .Select(player => new PlayerTotal(player.Player, (int)player.Items, player.Value))
                .ToArray();

            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            await using var journal = new JournalStore(":memory:");
            using var tracker = StartTracker(profiles, profileVm, new JournalService(journal));

            var previousEvents = AppServices.Events;
            var previousSessions = AppServices.Sessions;
            SetService(nameof(AppServices.Events), events);
            SetService(nameof(AppServices.Sessions), tracker);
            try
            {
                var vm = new LootLogViewModel();
                vm.Activate();
                var ready = await WaitForAsync(
                    () => vm.Rows.Count == expectedRows.Count && vm.Players.Count == expectedPlayers.Length,
                    10_000);
                Assert.True(ready, $"rows={vm.Rows.Count}/{expectedRows.Count}, players={vm.Players.Count}/{expectedPlayers.Length}, status={vm.Status}");
                Assert.Equal(expectedRows, vm.Rows);
                Assert.Equal(expectedPlayers, vm.Players);
                Assert.Equal(
                    $"Loot events: {expectedTotals.Events} | Players: {expectedTotals.Players} | Period: All time",
                    vm.Status);
            }
            finally
            {
                SetService(nameof(AppServices.Events), previousEvents);
                SetService(nameof(AppServices.Sessions), previousSessions);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void LootRefreshChunksRowsAndPlayerTotalsSeparately()
    {
        var source = Source("ViewModels", "LootLogViewModel.cs");
        Assert.Contains("private int _refreshGeneration;", source);
        // Two independent ApplyAsync passes: one for the grid, one for the ranking.
        Assert.Contains("Rows, loots, GridRowChunker.YieldToDispatcherAsync,", source);
        Assert.Contains("Players, playerTotals, GridRowChunker.YieldToDispatcherAsync,", source);
        Assert.Contains("QueryLootPlayerAggregatesAsync(character, prefix)", source);
        Assert.Contains("Loot events: {totals.Events} | Players: {totals.Players}", source);
    }

    // ---- 21: optimizer tab renders before recalculate starts ----

    [Fact]
    public void OptimizerActivationDefersRecalculateUntilAfterTabPaint()
    {
        // Before: InitializeAsync ran weights + presets + collect/rank inside Activate
        // and blocked first tab paint 194–336 ms. After: BeginInvoke queues the work
        // for a later dispatcher turn; the same generation-guarded passes still fill
        // AllRanked/Rows and Status when they complete.
        var source = Source("ViewModels", "OptimizerViewModel.cs");
        Assert.Contains("UiDispatch.BeginInvoke(() => _ = InitializeAsync());", source);
        var activate = source.IndexOf("public void Activate()", StringComparison.Ordinal);
        var next = source.IndexOf("private async Task InitializeAsync()", activate, StringComparison.Ordinal);
        var body = source[activate..next];
        Assert.DoesNotContain("_ = InitializeAsync();", body.Replace(
            "UiDispatch.BeginInvoke(() => _ = InitializeAsync());", ""));
        var initialize = source[next..];
        var end = initialize.IndexOf("public event PropertyChangedEventHandler?", StringComparison.Ordinal);
        Assert.Contains("await ReloadWeightsAsync().ConfigureAwait(true);", initialize[..end]);
        Assert.Contains("await RefreshPresetsAsync().ConfigureAwait(true);", initialize[..end]);
        Assert.Contains("await RecalculateAsync().ConfigureAwait(true);", initialize[..end]);
    }
}
