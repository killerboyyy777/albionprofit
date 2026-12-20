using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Regressions for the fresh-lifecycle sweep: a game stop must not close the journal
/// session while the app stays up, a game restart must cancel the close countdown,
/// and an already-running game at launch must not pop the main window.
/// </summary>
public sealed class LifecycleFreshSweepTests
{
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

    /// <summary>Extracts a method body by signature using brace matching.</summary>
    private static string Method(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method signature not found: {signature}");
        var open = source.IndexOf('{', start);
        Assert.True(open >= 0, $"Method body not found: {signature}");
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source[open..(i + 1)];
            }
        }
        throw new InvalidOperationException($"Unbalanced braces for: {signature}");
    }

    [Fact]
    public async Task SessionSurvivesGameStopWhenAppStaysUp()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-lifecycle-sweep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            var state = await profiles.LoadStateAsync();
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });

            await tracker.StartWithCharacterAsync("Alice");
            var sessionId = tracker.CurrentSessionId;
            Assert.NotEmpty(sessionId);
            Assert.Equal(sessionId, await journal.GetOpenSessionAsync("Alice"));

            // A game stop stops capture. Via Capture.StatusChanged that calls StopCapture,
            // which releases the detected identity but must leave the session open.
            tracker.ListenTo(new ManualCharacterChangeSource());
            Assert.True(tracker.IsCaptureActive);
            tracker.StopCapture();
            Assert.False(tracker.IsCaptureActive);

            // The app is still up (CloseWithGame off, or the countdown cancelled): later
            // events must still stamp the same session and the journal row stays open.
            Assert.Equal(sessionId, tracker.CurrentSessionId);
            Assert.Equal(sessionId, tracker.Stamp("trade").SessionId);
            Assert.Equal(sessionId, await journal.GetOpenSessionAsync("Alice"));

            // Only the real shutdown path closes the session.
            await tracker.CloseActiveSessionAsync();
            Assert.Equal("", tracker.CurrentSessionId);
            Assert.Null(await journal.GetOpenSessionAsync("Alice"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void GameStopHandlerLeavesSessionOpenButShutdownClosesIt()
    {
        var services = Read("src/AlbionProfit.App/Services/AppServices.cs");
        var stopped = Method(services, "Task OnGameStoppedAsync()");
        Assert.Contains("Capture.Stop()", stopped);
        Assert.Contains("FlushAsync()", stopped);
        Assert.Contains("CountdownWindow.Show(5", stopped);
        Assert.DoesNotContain("CloseActiveSessionAsync", stopped);

        var app = Read("src/AlbionProfit.App/App.xaml.cs");
        // Shutdown cleanup now runs in ExitAsync so the dispatcher is never blocked.
        var exit = Method(app, "Task ExitAsync()");
        Assert.Contains("CloseActiveSessionAsync", exit);
        Assert.Contains("FlushAsync", exit);
    }

    [Fact]
    public void GameStartCancelsPendingCountdownWithoutChangingTrayBehaviour()
    {
        var services = Read("src/AlbionProfit.App/Services/AppServices.cs");
        Assert.Contains("private static CountdownWindow? _countdownWindow;", services);

        var started = Method(services, "void OnGameStarted()");
        Assert.Contains("CancelCloseCountdown()", started);
        Assert.Contains("window.Show()", started);
        Assert.Contains("window.Activate()", started);
        Assert.Contains("WindowState.Minimized", started);

        var cancel = Method(services, "void CancelCloseCountdown()");
        Assert.Contains("_countdownWindow = null", cancel);
        Assert.Contains("countdown.Cancel()", cancel);

        var countdown = Read("src/AlbionProfit.App/Views/CountdownWindow.xaml.cs");
        var cancelWindow = Method(countdown, "void Cancel()");
        Assert.Contains("_timer.Stop()", cancelWindow);
        Assert.Contains("Close()", cancelWindow);
        Assert.DoesNotContain("_onComplete()", cancelWindow);
    }

    [Fact]
    public async Task FirstProbeTreatsAlreadyRunningGameAsBaselineAndLaterTransitionsWork()
    {
        var running = true; // game already up when the app launches (e.g. --minimized)
        var started = 0;
        var stopped = 0;
        var startedEvents = 0;
        var stoppedEvents = 0;
        var settings = new LifecycleSettings { StartWithGame = true, CloseWithGame = true };
        using var watcher = new GameLifecycleWatcher(
            () => running, () => settings, () => started++,
            () => { stopped++; return Task.CompletedTask; });
        watcher.GameStarted += (_, _) => startedEvents++;
        watcher.GameStopped += (_, _) => stoppedEvents++;

        // First probe: establishes the baseline, fires no start action or event.
        await watcher.CheckAsync();
        Assert.True(watcher.IsGameRunning);
        Assert.Equal(0, started);
        Assert.Equal(0, startedEvents);
        Assert.Equal(0, stopped);
        Assert.Equal(0, stoppedEvents);

        // A genuine stop transition still fires.
        running = false;
        await watcher.CheckAsync();
        Assert.False(watcher.IsGameRunning);
        Assert.Equal(1, stopped);
        Assert.Equal(1, stoppedEvents);

        // A genuine start transition still fires.
        running = true;
        await watcher.CheckAsync();
        Assert.True(watcher.IsGameRunning);
        Assert.Equal(1, started);
        Assert.Equal(1, startedEvents);
    }
}
