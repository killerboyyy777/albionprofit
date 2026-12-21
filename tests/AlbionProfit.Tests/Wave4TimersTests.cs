using System.Reflection;
using System.Runtime.CompilerServices;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Regressions for wave-four timing, cancellation and suppressed-alert fixes.</summary>
public sealed class Wave4TimersTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static Opportunity Opp(double profit = 5000, string itemId = "T4_CLOTH") =>
        new("Flipper", "flip", itemId, "Black Market", profit, 20, 2000, 1, 1, Start, 1,
            RequiredSilver: 1000, Origin: "Bridgewatch");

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

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    // ---- Finding 9: timer ticks own a token and a tracked task, stop awaits boundedly ----

    [Fact]
    public void TimerServicesTrackCancelAndAwaitTheirTickTask()
    {
        var scanner = Source("Services", "DealScanner.cs");
        Assert.Contains("new CancellationTokenSource()", scanner);
        Assert.Contains("_runningTask = RunTickAsync(token)", scanner);
        Assert.Contains("CaptureLog.WriteError(typeof(DealScanner), exception)", scanner);
        Assert.Contains("running.Wait(StopTimeout)", scanner);
        Assert.Contains("cts?.Cancel()", scanner);
        Assert.DoesNotContain("_ = CheckAsync()", scanner);

        var watcher = Source("Services", "GameLifecycleWatcher.cs");
        Assert.Contains("new CancellationTokenSource()", watcher);
        Assert.Contains("_runningTask = RunTickAsync(token)", watcher);
        Assert.Contains("CaptureLog.WriteError(typeof(GameLifecycleWatcher), exception)", watcher);
        Assert.Contains("running.Wait(StopTimeout)", watcher);
        Assert.Contains("cts?.Cancel()", watcher);
        Assert.DoesNotContain("_ = CheckAsync()", watcher);
    }

    [Fact]
    public void ScannerStillResolvesTheActiveCharacterForRulesAndAlerts()
    {
        var source = Source("Services", "DealScanner.cs");
        Assert.Contains("AppServices.Sessions?.CurrentCharacter", source);
        Assert.Contains("var rules = _rules(character)", source);
        Assert.Contains("_alerts.Raise(opportunity, at, character)", source);
    }

    [Fact]
    public async Task CancelledScannerTickRaisesNoAlerts()
    {
        var center = new AlertCenter();
        var scanner = new DealScanner(new FakeTimeSource(),
            _ => Task.FromResult<IReadOnlyList<Opportunity>>([Opp()]),
            _ => new DoabilityVerdict(true, []),
            () => new AlertSettings { ScanIntervalSeconds = 60 },
            _ => [],
            center);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => scanner.CheckAsync(Start, cts.Token));
        Assert.Empty(center.Visible(Start));
    }

    [Fact]
    public async Task CancelledWatcherCheckTakesNoLifecycleAction()
    {
        var running = false;
        var starts = 0;
        var stops = 0;
        var settings = new LifecycleSettings { StartWithGame = true, CloseWithGame = true };
        using var watcher = new GameLifecycleWatcher(
            () => running, () => settings, () => starts++,
            () => { stops++; return Task.CompletedTask; });

        await watcher.CheckAsync(); // baseline at "not running"
        running = true;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watcher.CheckAsync(cts.Token));
        Assert.Equal(0, starts);
        Assert.Equal(0, stops);
    }

    // ---- Finding 10: journal commands are async and cancellable ----

    [Fact]
    public void JournalCommandsDoNotBlockTheDispatcher()
    {
        var source = Source("ViewModels", "JournalViewModel.cs");
        Assert.DoesNotContain("GetAwaiter().GetResult()", source);
        Assert.Contains("new RelayCommand(AddAsync, ex =>", source);
        Assert.Contains("new RelayCommand(EditAsync", source);
        Assert.Contains("new RelayCommand(DeleteAsync", source);
        Assert.Contains("new RelayCommand(ExportAsync", source);
        Assert.Contains("new RelayCommand(ImportAsync", source);
        Assert.Contains("CancelCommand = new RelayCommand(Cancel", source);
        Assert.Contains("new CancellationTokenSource()", source);
        Assert.Contains("cts.Cancel()", source);
        // Progress and success feedback, including the CSV round-trip messages.
        Assert.Contains("Importing CSV", source);
        Assert.Contains("Imported {result.Imported} entries", source);
        Assert.Contains("Exported {exported} entries", source);
    }

    // ---- Finding 11: restoring an unchanged preset name still notifies the binding ----

    [Fact]
    public void RestoringAnUnchangedPresetNameStillRaisesPropertyChanged()
    {
        // Only the private setter helper is under test; constructing through the
        // uninitialized object avoids dragging in AppServices/WPF initialization.
        var vm = (OptimizerViewModel) RuntimeHelpers.GetUninitializedObject(typeof(OptimizerViewModel));
        var raised = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(OptimizerViewModel.PresetName)) raised++;
        };
        var restore = typeof(OptimizerViewModel).GetMethod(
            "SetPresetNameSilently", BindingFlags.NonPublic | BindingFlags.Instance)!;

        restore.Invoke(vm, ["Balanced"]);
        restore.Invoke(vm, ["Balanced"]); // unchanged value must still notify

        Assert.Equal("Balanced", vm.PresetName);
        Assert.Equal(2, raised);
    }

    // ---- Finding 12: dismissed suppressed alerts must not displace newer ones ----

    [Fact]
    public void DismissedEvictedAlertIsNotReinsertedOnRescan()
    {
        var center = new AlertCenter();
        var dismissed = center.Raise(Opp(), Start, "Alice");
        center.Dismiss(dismissed.Id);
        for (var i = 0; i < 120; i++) center.Raise(Opp(itemId: $"ITEM_{i}"), Start, "Alice");

        var before = center.Snapshot();
        Assert.DoesNotContain(before, alert => alert.Id == dismissed.Id);
        var newest = before[0].Id;

        var re = center.Raise(Opp(), Start, "Alice");
        Assert.Equal(dismissed.Id, re.Id); // still deduplicated as dismissed
        var after = center.Snapshot();
        Assert.DoesNotContain(after, alert => alert.Id == dismissed.Id); // not reinserted
        Assert.Contains(after, alert => alert.Id == newest); // newest alert survived
    }

    [Fact]
    public void ActiveSnoozeStillReentersTheNewestListAndExpires()
    {
        var center = new AlertCenter();
        var snoozed = center.Raise(Opp(), Start, "Alice");
        var until = Start.AddHours(2);
        center.Snooze(snoozed.Id, until);
        for (var i = 0; i < 120; i++) center.Raise(Opp(itemId: $"ITEM_{i}"), Start, "Alice");

        center.Raise(Opp(), Start, "Alice");
        Assert.Contains(center.Snapshot(), alert => alert.Id == snoozed.Id);
        Assert.DoesNotContain(center.Visible(Start.AddMinutes(30)), alert => alert.Id == snoozed.Id);
        Assert.Contains(center.Visible(until.AddMinutes(1)), alert => alert.Id == snoozed.Id);
    }

    [Fact]
    public void DismissedSnoozedAlertIsNotReinsertedEither()
    {
        var center = new AlertCenter();
        var alert = center.Raise(Opp(), Start, "Alice");
        var until = Start.AddHours(2);
        center.Snooze(alert.Id, until);
        center.Dismiss(alert.Id);
        for (var i = 0; i < 120; i++) center.Raise(Opp(itemId: $"ITEM_{i}"), Start, "Alice");

        center.Raise(Opp(), Start, "Alice");
        Assert.DoesNotContain(center.Snapshot(), entry => entry.Id == alert.Id);
    }
}
