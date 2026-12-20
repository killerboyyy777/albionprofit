using Xunit;

namespace AlbionProfit.Tests;

public sealed class Wave7LifecycleTests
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
    public void CountdownOwnerIsOnlySetWhenLoaded()
    {
        var source = Source("Views", "CountdownWindow.xaml.cs");
        Assert.Contains("owner is { IsLoaded: true }", source);
        Assert.DoesNotContain("Owner = Application.Current?.MainWindow;", source);
    }

    [Fact]
    public void RestoreSignalIsCreatedBeforeDatasetLoad()
    {
        var app = Source("App.xaml.cs");
        var signal = app.IndexOf("_restoreSignal = new EventWaitHandle", StringComparison.Ordinal);
        var init = app.IndexOf("AppServices.InitializeAsync()", StringComparison.Ordinal);
        Assert.True(signal > 0 && init > signal);
        var listener = app.IndexOf("_restoreListener = Task.Run", StringComparison.Ordinal);
        Assert.True(listener > init);
    }

    [Fact]
    public void RestartRegistrationExcludesCrashHangPatchAndReboot()
    {
        var app = Source("App.xaml.cs");
        Assert.Contains("RegisterApplicationRestart(null, 1 | 2 | 4 | 8)", app);
        Assert.DoesNotContain("RegisterApplicationRestart(null, 0)", app);
    }

    [Fact]
    public void CancelWaitAwaitsRollbackAndSwallowsFaults()
    {
        var vm = Body(Source("ViewModels", "JournalViewModel.cs"),
            "public async Task CancelActiveOperationAsync", 1400);
        Assert.Contains("PendingRollback", vm);
        Assert.Contains("catch (Exception)", vm);
        var service = Source("Journal", "JournalService.cs");
        Assert.Contains("public Task? PendingRollback { get; private set; }", service);
    }
}
