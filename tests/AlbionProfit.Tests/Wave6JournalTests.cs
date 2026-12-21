using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;

using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Regression tests for the wave-6 journal rollback, cancellation and Add-status findings.</summary>
[Collection("StaticAppServices")]
public sealed class Wave6JournalTests
{
    private const string Header =
        "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";

    private static string Row(string group, int minute, string realized) =>
        string.Join(",", group, $"2026-12-20T12:{minute:00}:00.000Z", "Alice", "s1", "trade",
            "T4_CLOTH", "1", realized, "0", $"note-{group}-{minute}");

    private static string SessionlessRow(string group, int minute, string realized) =>
        string.Join(",", group, $"2026-12-20T12:{minute:00}:00.000Z", "Alice", "", "trade",
            "T4_CLOTH", "1", realized, "0", $"note-{group}-{minute}");

    private static string[] Legs(string group, int legs, string realized) =>
        Enumerable.Range(0, legs).Select(minute => Row(group, minute, realized)).ToArray();

    private static string WriteCsv(IEnumerable<string> lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-wave6-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static void SetService(string name, object? value) =>
        typeof(AppServices).GetProperty(name)!.GetSetMethod(true)!.Invoke(null, [value]);

    /// <summary>An uninitialized VM keeps the command wiring under test out of AppServices setup.</summary>
    private static JournalViewModel NewIdleViewModel() =>
        (JournalViewModel)RuntimeHelpers.GetUninitializedObject(typeof(JournalViewModel));

    private static readonly MethodInfo RunAsyncMethod = typeof(JournalViewModel)
        .GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static Task RunOperation(JournalViewModel vm, Func<CancellationToken, Task> work) =>
        (Task)RunAsyncMethod.Invoke(vm, ["Working…", work])!;

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    // ---- Finding 2: any import failure rolls back the groups it touched ----

    [Fact]
    public async Task ImportFailureAfterLegRollsBackGroupAndRetrySucceeds()
    {
        var path = WriteCsv(new[] { Header }
            .Concat(Legs("g1", 3, "10"))
            .Concat(Legs("g2", 3, "20")));
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            var failed = false;

            // The seam throws after g1's first committed leg: an ArgumentException from
            // the store used to leave that leg behind and make the retry skip the group.
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ImportCsvAsync(path, leg =>
            {
                if (!failed && string.Equals(leg, "g1", StringComparison.Ordinal))
                {
                    failed = true;
                    throw new InvalidOperationException("injected write failure");
                }
            }));

            Assert.False(await store.HasGroupAsync("g1"));
            Assert.False(await store.HasGroupAsync("g2"));
            Assert.Equal(0, (await service.SummaryAsync(new JournalFilter())).Count);

            Assert.Equal(6, await service.ImportCsvAsync(path));
            var rows = await service.QueryAsync(new JournalFilter());
            Assert.Equal(6, rows.Count);
            Assert.Equal(3, rows.Count(row => row.GroupId == "g1"));
            Assert.Equal(3, rows.Count(row => row.GroupId == "g2"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ImportRejectsSessionlessRowsBeforeAnyWriteAndRetrySucceeds()
    {
        var path = WriteCsv(new[] { Header, Row("good", 0, "5"), SessionlessRow("bad", 1, "7") });
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);

            await Assert.ThrowsAsync<ArgumentException>(() => service.ImportCsvAsync(path));

            // Validation happens before the first write, so even the valid group is intact.
            Assert.False(await store.HasGroupAsync("good"));
            Assert.False(await store.HasGroupAsync("bad"));
            Assert.Equal(0, (await service.SummaryAsync(new JournalFilter())).Count);

            File.WriteAllText(path, string.Join("\n", new[] { Header, Row("good", 0, "5"), Row("bad", 1, "7") }) + "\n");
            Assert.Equal(2, await service.ImportCsvAsync(path));
            Assert.Equal(2, (await service.QueryAsync(new JournalFilter())).Count);
            Assert.True(await store.HasGroupAsync("good"));
            Assert.True(await store.HasGroupAsync("bad"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- Finding 3: ActiveOperation can be cancelled and awaited from ExitAsync ----

    [Fact]
    public async Task ActiveOperationIsPublishedAndCancelledOperationIsAwaited()
    {
        var vm = NewIdleViewModel();
        Assert.Null(vm.ActiveOperation);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Work(CancellationToken token)
        {
            started.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }

        var operation = RunOperation(vm, Work);
        Assert.Same(operation, vm.ActiveOperation);
        Assert.True(vm.IsBusy);
        await started.Task;

        await vm.CancelActiveOperationAsync();
        await operation;

        Assert.Null(vm.ActiveOperation);
        Assert.False(vm.IsBusy);
        Assert.Equal("Operation cancelled.", vm.Status);
    }

    [Fact]
    public async Task CancelActiveOperationAsyncIsSafeWhenIdle()
    {
        var vm = NewIdleViewModel();
        await vm.CancelActiveOperationAsync();
        Assert.Null(vm.ActiveOperation);
        Assert.False(vm.IsBusy);
    }

    // ---- Finding 4: Add reports an error status instead of sticking on "Adding entry…" ----

    [Fact]
    public async Task AddWithoutActiveSessionReportsErrorAndWritesNothing()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave6-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            var state = new ProfileState(new AccountSettings(), new ObservableCollection<CharacterProfile>(), null);
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileVm, service, () => { });

            var previousState = AppServices.ProfileState;
            var previousSessions = AppServices.Sessions;
            var previousJournal = AppServices.JournalService;
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), tracker);
            SetService(nameof(AppServices.JournalService), service);
            try
            {
                var vm = new JournalViewModel();
                vm.Draft.ItemId = "T4_CLOTH";
                vm.AddCommand.Execute(null);

                Assert.True(vm.StatusIsError);
                Assert.Contains("no active session", vm.Status, StringComparison.OrdinalIgnoreCase);
                Assert.False(vm.IsBusy);
                Assert.Null(vm.ActiveOperation);
                Assert.Equal(0, (await service.SummaryAsync(new JournalFilter())).Count);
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
    public async Task AddFailureSetsErrorStatusAndResetsBusy()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave6-{Guid.NewGuid():N}");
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
            Assert.False(string.IsNullOrWhiteSpace(tracker.CurrentSessionId));

            // The store is disposed so the journal write fails even with a session.
            var brokenStore = new JournalStore(":memory:");
            await brokenStore.DisposeAsync();
            var brokenService = new JournalService(brokenStore);

            var previousState = AppServices.ProfileState;
            var previousSessions = AppServices.Sessions;
            var previousJournal = AppServices.JournalService;
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), tracker);
            SetService(nameof(AppServices.JournalService), brokenService);
            try
            {
                var vm = new JournalViewModel();
                vm.Draft.ItemId = "T4_CLOTH";
                vm.AddCommand.Execute(null);

                await WaitForAsync(() => vm.Status.Contains("Add failed", StringComparison.OrdinalIgnoreCase));
                Assert.True(vm.StatusIsError);
                Assert.False(vm.IsBusy);
                Assert.Null(vm.ActiveOperation);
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
}
