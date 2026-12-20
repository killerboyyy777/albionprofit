using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class Wave3InfraTests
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
    public void OneVersionFeedsMsiArpAndAbout()
    {
        var wixproj = File.ReadAllText(Path.Combine(RepoRoot, "installer", "AlbionProfit.Installer.wixproj"));
        var product = File.ReadAllText(Path.Combine(RepoRoot, "installer", "Product.wxs"));
        var settings = Source("ViewModels", "SettingsViewModel.cs");
        Assert.Contains("ProductVersion=$(Version)", wixproj);
        Assert.Contains("Version=\"$(var.ProductVersion).0\"", product);
        Assert.Contains("Value=\"$(var.ProductVersion).0\"", product);
        Assert.Contains("AllowSameVersionUpgrades=\"yes\"", product);
        Assert.Contains("AssemblyInformationalVersionAttribute", settings);
    }

    [Fact]
    public void InstallerRunKeyIsAdoptedOnFirstLoad()
    {
        var source = Source("Services", "AppServices.cs");
        var start = source.IndexOf("LoginStartup = new RegistryLoginStartup()", StringComparison.Ordinal);
        var tail = source[start..(start + 400)];
        Assert.Contains("LoginStartup.IsEnabled", tail);
        Assert.Contains("Lifecycle.StartAtLogin = true", tail);
    }

    [Fact]
    public void DiagnosticsReachAPersistentRollingLog()
    {
        var log = Source("Capture", "CaptureLog.cs");
        Assert.Contains("File.AppendAllText", log);
        Assert.Contains("MaxFileBytes", log);
        var command = Source("Common", "RelayCommand.cs");
        var debouncer = Source("Common", "SelectionDebouncer.cs");
        Assert.Contains("CaptureLog.WriteError", command);
        Assert.Contains("CaptureLog.WriteError", debouncer);

        CaptureLog.WriteError(typeof(Wave3InfraTests), new InvalidOperationException("wave3-log-probe"));
        Assert.Contains("wave3-log-probe", CaptureLog.LastError ?? "");
        Assert.True(File.Exists(Path.Combine(CaptureLog.LogDirectory, "app.log")));
    }

    [Fact]
    public async Task StaleOpenSessionIsClosedAtStartup()
    {
        await using var store = new JournalStore(":memory:");
        var started = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await store.StartSessionAsync("Alice", "stale-session", started);
        Assert.Equal("stale-session", await store.GetOpenSessionAsync("Alice"));

        await store.CloseStaleOpenSessionsAsync("Alice", started.AddDays(1));

        Assert.Null(await store.GetOpenSessionAsync("Alice"));
    }

    [Fact]
    public void ScannerRaisesAlertsForTheActiveCharacter()
    {
        var source = Source("Services", "DealScanner.cs");
        Assert.Contains("AppServices.Sessions?.CurrentCharacter", source);
        Assert.Contains("_alerts.Raise(opportunity, at, character)", source);
    }
}
