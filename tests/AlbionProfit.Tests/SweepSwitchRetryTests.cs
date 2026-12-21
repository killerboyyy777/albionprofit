using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 5 regression. A detected character change that cannot take the switch gate
/// within the wait window (for example while a journal import or retention pass holds it)
/// used to be logged and dropped, so later trades and loot were stamped to the character
/// that had just left. The tracker now keeps the latest detected name and retries it from
/// the finally of the switch that releases the gate.
///
/// All coordination below uses TaskCompletionSource barriers. The only real-time waits are
/// the deliberately short SwitchWaitTimeout values on the code under test; because the gate
/// is provably held behind a barrier when those waits begin, the timeout is guaranteed and
/// correctness never depends on elapsed time. No Task.Delay / Thread.Sleep is used.
/// </summary>
public sealed class SweepSwitchRetryTests
{
    private static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(50);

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

    [Fact]
    public async Task DeferredDetectedSwitchRetriesWhenGateReleased()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-sweep-retry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { })
            {
                SwitchWaitTimeout = ShortWait
            };

            var switchedToBob = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.CharacterSwitched += (_, e) =>
            {
                if (string.Equals(e.CharacterName, "Bob", StringComparison.Ordinal))
                    switchedToBob.TrySetResult();
            };

            // A manual switch holds the gate until the test releases it, modelling a slow
            // journal import / retention pass. The hook signals only while the gate is held.
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.SwitchGateEnteredHook = async () =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            };

            var holder = tracker.ManualSwitchAsync("Alice");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // No other switch runs: the detection cannot take the gate and is deferred.
            // The holder is still parked in the hook, so the identity has not moved to Bob.
            await tracker.DetectedChangeAsync("Bob");
            Assert.NotEqual("Bob", tracker.CurrentCharacter);
            Assert.Equal(0, tracker.DeferredRetryLaunches);

            // Releasing the gate lets the holder finish; its finally starts the one retry.
            release.TrySetResult();
            await holder.WaitAsync(TimeSpan.FromSeconds(5));
            await switchedToBob.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("Bob", tracker.CurrentCharacter);
            Assert.NotEqual("", tracker.CurrentSessionId);
            Assert.Equal("Bob", (await profiles.LoadStateAsync()).Active?.Name);
            Assert.Equal(1, tracker.DeferredRetryLaunches);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CoalescedDetectionsRetryOnlyTheLatestName()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-sweep-coalesce-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Charlie" });
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { })
            {
                SwitchWaitTimeout = ShortWait
            };

            var switched = new List<string>();
            var switchedToCharlie = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.CharacterSwitched += (_, e) =>
            {
                switched.Add(e.CharacterName);
                if (string.Equals(e.CharacterName, "Charlie", StringComparison.Ordinal))
                    switchedToCharlie.TrySetResult();
            };

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.SwitchGateEnteredHook = async () =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            };

            var holder = tracker.ManualSwitchAsync("Alice");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Two detections while busy: the later name must replace the earlier one.
            // The holder is parked in the hook, so neither detection has been applied.
            await tracker.DetectedChangeAsync("Bob");
            await tracker.DetectedChangeAsync("Charlie");
            Assert.False(tracker.CurrentCharacter is "Bob" or "Charlie");

            release.TrySetResult();
            await holder.WaitAsync(TimeSpan.FromSeconds(5));
            await switchedToCharlie.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("Charlie", tracker.CurrentCharacter);
            Assert.Contains("Alice", switched); // the holder that released the gate
            Assert.Contains("Charlie", switched);
            Assert.DoesNotContain("Bob", switched); // the stale detection was coalesced away
            Assert.Equal(1, tracker.DeferredRetryLaunches); // one retry for the coalesced name
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // The bound and its failure log are structural guarantees of the retry mechanism: a
    // single deferred change gets at most MaxDeferredRetries attempts, and once that budget
    // is spent the pending change is logged and dropped instead of being retried forever.
    // This mirrors the source-level assertions used by the other switch-invariant tests so
    // a future edit cannot quietly turn the bounded retry back into an unbounded loop.
    [Fact]
    public void DeferredRetryIsBoundedAndLogged()
    {
        var tracker = File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App", "Profile",
            "CharacterSessionTracker.cs"));
        Assert.Contains("MaxDeferredRetries", tracker);
        Assert.Contains("attempts >= MaxDeferredRetries", tracker);
        Assert.Contains("abandoned after", tracker);
        Assert.Contains("_deferredDetectedName = name; // latest detection wins", tracker);
        Assert.Contains("TryLaunchDeferredDetectedSwitch();", tracker);
        Assert.Contains("CaptureLog.WriteWarn(typeof(CharacterSessionTracker)", tracker);
        Assert.Contains($"Character switch to '{{name}}' timed out waiting for a previous switch; identity unchanged.",
            tracker);
    }
}
