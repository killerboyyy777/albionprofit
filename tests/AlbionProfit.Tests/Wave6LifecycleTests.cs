using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class Wave6LifecycleTests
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

    private static string Body(string source, string marker, int length)
    {
        var start = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"missing {marker}");
        return source[start..Math.Min(source.Length, start + length)];
    }

    [Fact]
    public void CountdownClosesTheWindowInsteadOfShuttingDownDirectly()
    {
        var services = Body(Source("Services", "AppServices.cs"),
            "CountdownWindow.Show(5", 400);
        Assert.Contains("MainWindow?.Close()", services);
        Assert.DoesNotContain("Application.Current?.Shutdown()", services);
    }

    [Fact]
    public void ExitCancelsJournalOperationBeforeCheckpoint()
    {
        var exit = Body(Source("App.xaml.cs"), "private async Task ExitAsync", 2400);
        var cancel = exit.IndexOf("CancelActiveOperationAsync", StringComparison.Ordinal);
        var checkpoint = exit.IndexOf("FlushAsync()", StringComparison.Ordinal);
        Assert.True(cancel > 0 && checkpoint > cancel);
    }

    [Fact]
    public void RestoreListenerStartsAfterTheMainWindowAndIsJoinedOnExit()
    {
        var app = Source("App.xaml.cs");
        var window = app.IndexOf("MainWindow = window", StringComparison.Ordinal);
        var listener = app.IndexOf("_restoreListener = Task.Run", StringComparison.Ordinal);
        Assert.True(listener > window);
        var exit = Body(app, "protected override void OnExit", 1200);
        Assert.Contains("_restoreStop.Cancel()", exit);
        Assert.Contains("_restoreListener?.Wait(", exit);
        Assert.True(exit.IndexOf("_restoreListener?.Wait(", StringComparison.Ordinal)
                    < exit.IndexOf("_restoreSignal?.Dispose()", StringComparison.Ordinal));
    }

    [Fact]
    public void StartupShowsProgressAndRegistersForRestart()
    {
        var app = Source("App.xaml.cs");
        Assert.Contains("RegisterApplicationRestart(null, 1 | 2 | 4 | 8)", app);
        Assert.Contains("ShowStartupProgress()", app);
        Assert.True(app.IndexOf("ShowStartupProgress()", StringComparison.Ordinal)
                    < app.IndexOf("AppServices.InitializeAsync()", StringComparison.Ordinal));
    }

    [Fact]
    public void DatasetFailureKeepsTheShellRunning()
    {
        var services = Body(Source("Services", "AppServices.cs"),
            "ItemCatalog.LoadAsync(datasets, cancellationToken)", 900);
        Assert.Contains("catch (Exception exception)", services);
        Assert.Contains("ItemCatalog.Empty()", services);
        Assert.Contains("CraftCatalog.Empty()", services);
        Assert.NotNull(typeof(ItemCatalog).GetMethod("Empty"));
        Assert.NotNull(typeof(CraftCatalog).GetMethod("Empty"));
    }

    [Fact]
    public void SwitchClosesASessionOpenedAfterShutdownBegan()
    {
        var tracker = Body(Source("Profile", "CharacterSessionTracker.cs"),
            "await _profiles.SetActiveAsync(name)", 500);
        Assert.Contains("AppServices.ShutdownRequested", tracker);
        Assert.Contains("CloseSessionAsync(name, newSession, now)", tracker);
    }
}
