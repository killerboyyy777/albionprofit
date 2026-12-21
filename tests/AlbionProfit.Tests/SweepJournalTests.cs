using System.Reflection;
using System.Windows.Data;

using AlbionProfit.App.Common;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>One regression test per finding in the journal sweep (1, 3, 4, 5, 6).</summary>
[Collection("StaticAppServices")]
public sealed class SweepJournalTests
{
    private const string Header =
        "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";

    private static readonly DateTimeOffset When = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static string Row(string group, int minute, string realized) =>
        string.Join(",", group, $"2026-12-20T12:{minute:00}:00.000Z", "Alice", "s1", "trade",
            "T4_CLOTH", "1", realized, "0", $"note-{group}-{minute}");

    private static string[] Legs(string group, int legs, string realized) =>
        Enumerable.Range(0, legs).Select(minute => Row(group, minute, realized)).ToArray();

    private static string WriteCsv(IEnumerable<string> lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-sweep-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static void SetService(string name, object? value) =>
        typeof(AppServices).GetProperty(name)!.GetSetMethod(true)!.Invoke(null, [value]);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private static int SessionSubscriberCount(CharacterSessionTracker tracker)
    {
        var field = typeof(CharacterSessionTracker).GetField("CharacterSwitched",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        return ((EventHandler<CharacterChangedEventArgs>?)field.GetValue(tracker))
            ?.GetInvocationList().Length ?? 0;
    }

    private static readonly MethodInfo RefreshAsyncMethod = typeof(JournalViewModel)
        .GetMethod("RefreshAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static Task RefreshAsync(JournalViewModel vm) =>
        (Task)RefreshAsyncMethod.Invoke(vm, [CancellationToken.None])!;

    /// <summary>
    /// Detach both the WPF view and the collection it watches so headless grid fills do
    /// not cross a Dispatcher thread (the constructor's default view is thread-bound).
    /// </summary>
    private static void DetachRowsView(JournalViewModel vm)
    {
        var type = typeof(JournalViewModel);
        type.GetField("<RowsView>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, CollectionViewSource.GetDefaultView(new List<JournalDetail>()));
        type.GetField("<Rows>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new ResettableCollection<JournalDetail>());
    }

    // ---- Finding 1: a group left partial by a hard kill is completed, not skipped ----

    [Fact]
    public async Task PartialGroupFromHardKillIsCompletedNotSkippedOnRetry()
    {
        var path = WriteCsv(new[] { Header }.Concat(Legs("g1", 3, "10")));
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            // Simulate a hard kill after the first leg: it committed, no rollback ran.
            await service.AddAsync(new JournalEntryInput("trade", When, "Alice", "s1",
                "T4_CLOTH", 1, 10, 0, "note-g1-00", "g1"));
            Assert.Single(await service.QueryAsync(new JournalFilter()));

            // One stored leg is fewer than the three the CSV plans: the group must be
            // rebuilt, and the retry must not leave a duplicate of the surviving leg.
            Assert.Equal(3, await service.ImportCsvAsync(path));
            var rows = await service.QueryAsync(new JournalFilter());
            Assert.Equal(3, rows.Count);
            Assert.All(rows, row => Assert.Equal("g1", row.GroupId));

            // Complete group: every planned leg exists, so it is skipped as a unit.
            Assert.Equal(0, await service.ImportCsvAsync(path));
            Assert.Equal(3, (await service.QueryAsync(new JournalFilter())).Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- Finding 3: an unterminated quoted field at EOF is discarded ----

    [Fact]
    public async Task UnterminatedQuoteAtEofDiscardsTheSwallowedRows()
    {
        var lastFieldOpen = WriteCsv(new[]
        {
            Header, Row("g1", 0, "10"),
            string.Join(",", "g2", "2026-12-20T12:01:00.000Z", "Alice", "s1", "trade",
                "T4_CLOTH", "1", "10", "0", "\"unclosed note")
        });
        var swallowsFollowing = WriteCsv(new[]
        {
            Header, Row("g1", 0, "10"),
            string.Join(",", "g2", "2026-12-20T12:01:00.000Z", "Alice", "s1", "trade",
                "T4_CLOTH", "1", "10", "0", "\"swallows"),
            Row("g3", 2, "10")
        });
        try
        {
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                Assert.Equal(1, await service.ImportCsvAsync(lastFieldOpen));
                Assert.All(await service.QueryAsync(new JournalFilter()), row => Assert.Equal("g1", row.GroupId));
            }
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                Assert.Equal(1, await service.ImportCsvAsync(swallowsFollowing));
                Assert.All(await service.QueryAsync(new JournalFilter()), row => Assert.Equal("g1", row.GroupId));
            }
        }
        finally
        {
            File.Delete(lastFieldOpen);
            File.Delete(swallowsFollowing);
        }
    }

    // ---- Finding 4: pruning deltas session buckets, including orphan-character rows ----

    [Fact]
    public async Task PruningDeltasSessionBucketsIncludingOrphanCharacter()
    {
        await using var store = new JournalStore(":memory:");
        var old = DateTimeOffset.UtcNow.AddDays(-400);
        await store.StartSessionAsync("Alice", "old", old);
        await store.CloseSessionAsync("Alice", "old", old.AddDays(1));
        await store.AddAsync(new NewJournalEntry(old, "old", "manual", "T4_CLOTH",
            ProfitBasis.Realized, 1, 100, 0, ""), "Alice", "old");
        await store.AddAsync(new NewJournalEntry(old, "old", "manual", "T4_BAG",
            ProfitBasis.Realized, 1, 50, 0, ""), "", "old");

        Assert.Equal(100, (await store.GetSummaryAsync(JournalPeriod.Session, "old", "Alice")).RealizedProfit);
        Assert.Equal(50, (await store.GetSummaryAsync(JournalPeriod.Session, "old", "")).RealizedProfit);

        await store.PruneSessionsWithEntriesAsync(DateTimeOffset.UtcNow.AddDays(-365));

        Assert.Empty(await store.QueryDetailedAsync(session: "old"));
        Assert.Equal(0, (await store.GetSummaryAsync(JournalPeriod.Session, "old", "Alice")).RealizedProfit);
        Assert.Equal(0, (await store.GetSummaryAsync(JournalPeriod.Session, "old", "")).RealizedProfit);
        Assert.Equal(0, (await store.GetSummaryAsync(JournalPeriod.Session, "old", "Alice")).Entries);
        Assert.Equal(0, (await store.GetSummaryAsync(JournalPeriod.All, "all")).RealizedProfit);
    }

    // ---- Finding 5: the journal grid follows CharacterSwitched ----

    [Fact]
    public async Task JournalViewModelRefreshesOnCharacterSwitchAndUnsubscribesOnDispose()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-sweep-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileVm, service, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            var aliceSession = tracker.CurrentSessionId;
            await service.AddAsync(new JournalEntryInput("trade", DateTimeOffset.UtcNow, "Alice",
                aliceSession, "ITEM_A", 1, 10, 0, "alice"));

            var previousState = AppServices.ProfileState;
            var previousSessions = AppServices.Sessions;
            var previousJournal = AppServices.JournalService;
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), tracker);
            SetService(nameof(AppServices.JournalService), service);
            try
            {
                var vm = new JournalViewModel();
                DetachRowsView(vm);
                vm.Period = JournalPeriod.Session;
                await RefreshAsync(vm);
                Assert.Single(vm.Rows);

                var changes = 0;
                vm.PropertyChanged += (_, e) =>
                {
                    if (string.Equals(e.PropertyName, nameof(vm.Status), StringComparison.Ordinal))
                        Interlocked.Increment(ref changes);
                };
                var baseline = Volatile.Read(ref changes);

                await tracker.StartWithCharacterAsync("Bob");
                await WaitForAsync(() => Volatile.Read(ref changes) > baseline && vm.Rows.Count == 0);

                Assert.Empty(vm.Rows); // Bob's fresh session has no rows; the grid followed the switch
                Assert.True(Volatile.Read(ref changes) > baseline);
                Assert.NotEqual(aliceSession, tracker.CurrentSessionId);

                var subscribers = SessionSubscriberCount(tracker);
                Assert.True(subscribers > 0);
                vm.Dispose();
                Assert.Equal(subscribers - 1, SessionSubscriberCount(tracker));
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

    // ---- Finding 6: the deferred feed stamps a real session id ----

    [Fact]
    public async Task DeferredJournalFeedStampsActiveSession()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-sweep-feed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileVm, service, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            var session = tracker.CurrentSessionId;
            Assert.False(string.IsNullOrWhiteSpace(session));

            var previousSessions = AppServices.Sessions;
            SetService(nameof(AppServices.Sessions), tracker);
            try
            {
                var feed = new DeferredJournalFeed(service);
                await feed.OnTradeAsync("Alice", "T4_CLOTH", 100, DateTimeOffset.UtcNow);
                await feed.OnLootAsync("Alice", "T4_BAG", 25, DateTimeOffset.UtcNow);

                var rows = await service.QueryAsync(new JournalFilter());
                Assert.Equal(2, rows.Count);
                Assert.All(rows, row => Assert.Equal(session, row.SessionId));
                Assert.Equal(1, rows.Count(row => row.Kind == "trade"));
                Assert.Equal(1, rows.Count(row => row.Kind == "loot"));
            }
            finally
            {
                SetService(nameof(AppServices.Sessions), previousSessions);
            }

            // The injected provider path works without touching static AppServices.
            await using var injectedStore = new JournalStore(":memory:");
            var injectedService = new JournalService(injectedStore);
            var injected = new DeferredJournalFeed(injectedService, () => "injected-session");
            await injected.OnTradeAsync("Alice", "T4_CLOTH", 100, DateTimeOffset.UtcNow);
            Assert.Equal("injected-session",
                Assert.Single(await injectedService.QueryAsync(new JournalFilter())).SessionId);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
