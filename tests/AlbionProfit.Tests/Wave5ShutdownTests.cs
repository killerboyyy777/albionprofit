using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class Wave5ShutdownTests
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

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    [Fact]
    public void ExitDoesNotBlockTheDispatcher()
    {
        var app = Source("App.xaml.cs");
        var exit = app[(app.IndexOf("protected override void OnExit", StringComparison.Ordinal))..];
        Assert.DoesNotContain("GetAwaiter().GetResult()", exit);
        Assert.Contains("AppServices.RequestShutdown()", exit);
        Assert.Contains("_ = ExitAsync()", exit);
    }

    [Fact]
    public void ShutdownFlagAndBoundedGateProtectTheSession()
    {
        var tracker = Source("Profile", "CharacterSessionTracker.cs");
        Assert.Contains("AppServices.ShutdownRequested", tracker);
        Assert.Contains("_switchGate.WaitAsync(TimeSpan.FromSeconds(2)", tracker);
        Assert.Contains("UiDispatch.BeginInvoke", tracker);
        var services = Source("Services", "AppServices.cs");
        Assert.Contains("public static void RequestShutdown()", services);
    }

    [Fact]
    public void SecondInstanceSignalsTheRunningOne()
    {
        var app = Source("App.xaml.cs");
        Assert.Contains(@"Global\", app);
        Assert.Contains("EventWaitHandle.OpenExisting", app);
        Assert.Contains("RestoreWindow()", app);
    }

    [Fact]
    public void ExitToleratesPartiallyInitializedServices()
    {
        var app = Source("App.xaml.cs");
        Assert.Contains("AppServices.CaptureBus is { } bus", app);
        Assert.Contains("AppServices.Sessions is { } sessions", app);
    }

    [Fact]
    public async Task JournalRejectsEntriesWithoutASession()
    {
        await using var store = new JournalStore(":memory:");
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddDetailedAsync(
            new JournalEntryInput("trade", DateTimeOffset.UtcNow, "Alice", "", "T4_CLOTH", 1, 10, 0, "")));
    }

    [Fact]
    public void RetentionSkipsEmptyRebuildsAndQueuesTheFirstPass()
    {
        var journal = Source("Journal", "JournalStore.cs");
        Assert.Contains("if (sessions.Count == 0) return;", journal);
        var retention = Source("Services", "RetentionService.cs");
        Assert.Contains("Task.Run(() => ApplyAsync(token))", retention);
    }

    [Fact]
    public void GameStopActionIsFullyAwaited()
    {
        var watcher = Source("Services", "GameLifecycleWatcher.cs");
        Assert.DoesNotContain("_onGameStopped().WaitAsync", watcher);
        Assert.Contains("await _onGameStopped().ConfigureAwait(false)", watcher);
    }
}
