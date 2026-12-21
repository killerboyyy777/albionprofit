using System.Security.AccessControl;
using System.Security.Principal;
using AlbionProfit.App;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Sweep findings 4, 6 and 7: per-store startup recovery, the single-instance restore-event
/// race and the runtime-data directory DACL.
/// </summary>
[Collection("StaticAppServices")]
public sealed class SweepStartupRecoveryTests
{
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

    /// <summary>
    /// Finding 4: a corrupt disposable cache DB is deleted and recreated; a corrupt JSON
    /// settings column falls back to defaults; an unrecoverable file surfaces a friendly,
    /// file-named error with no raw SQLite/JSON provider text.
    /// </summary>
    [Fact]
    public async Task StartupRecoversFromCorruptCacheAndJsonSettings()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            // A non-database byte stream makes SqliteDatabase's first PRAGMA fail with a
            // raw provider exception; OpenStoreWithRecovery must delete it and try again.
            var marketPath = Path.Combine(root, "market.db");
            File.WriteAllBytes(marketPath, Encoding.UTF8.GetBytes("this is not a sqlite database"));
            await using (var market = AppServices.OpenStoreWithRecovery(marketPath, "Market cache",
                             path => new MarketStore(path), recreateOnCorruption: true))
            {
                await market.PutAsync("recovery-probe", "{}", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
                var cached = await market.GetAsync("recovery-probe");
                Assert.NotNull(cached);
                Assert.Equal("{}", cached.Payload);
            }
            Assert.True(File.Exists(marketPath), "the disposable cache DB must be recreated");

            // A valid SQLite DB whose settings column holds malformed JSON makes LoadAsync
            // throw JsonException; the loader must return defaults so startup continues.
            var alertsPath = Path.Combine(root, "alerts.db");
            CreateRawAlertsDb(alertsPath, "{not-valid-json");
            await using var alerts = AppServices.OpenStoreWithRecovery(alertsPath, "Alert settings",
                path => new AlertSettingsStore(path), recreateOnCorruption: false);
            var settings = await AppServices.LoadSettingsWithRecoveryAsync(alertsPath, "Alert settings",
                () => alerts.LoadAsync("europe"), () => new AlertSettings());
            Assert.Equal(60, settings.ScanIntervalSeconds);
            Assert.Equal(1000, settings.MinProfit);
            Assert.True(settings.Flipper);

            // A durable store cannot be recreated: the surfaced message names the file and
            // never carries the raw provider text.
            var journalPath = Path.Combine(root, "journal.db");
            File.WriteAllBytes(journalPath, Encoding.UTF8.GetBytes("this is not a sqlite database"));
            var failure = Assert.Throws<AppServices.StartupStoreException>(() =>
                AppServices.OpenStoreWithRecovery(journalPath, "Journal",
                    path => new JournalStore(path), recreateOnCorruption: false));
            Assert.Contains("journal.db", failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("SQLITE", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("not a database", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("malformed", failure.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// Finding 6: the restore event exists before the mutex decides ownership, and a losing
    /// second launch wakes the owner through a bounded OpenExisting retry instead of vanishing.
    /// </summary>
    [Fact]
    public void RestoreEventPrecedesMutexAndTheLoserCanWakeTheWinner()
    {
        // Ordering is the fix for the mutex/event race window.
        var app = File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App", "App.xaml.cs"));
        var restore = app.IndexOf("_restoreSignal = new EventWaitHandle", StringComparison.Ordinal);
        var mutex = app.IndexOf("new Mutex(", StringComparison.Ordinal);
        Assert.True(restore > 0 && mutex > restore, "the restore event must exist before the mutex guard");

        // Runtime: the bounded wake helper signals the owner's named event.
        var restoreName = "Local\\AlbionProfit-restore-" + Guid.NewGuid().ToString("N");
        using var ownerEvent = new EventWaitHandle(false, EventResetMode.AutoReset, restoreName);
        Assert.False(ownerEvent.WaitOne(TimeSpan.Zero));
        Assert.True(AlbionProfit.App.App.TryWakeRunningInstance(restoreName));
        Assert.True(ownerEvent.WaitOne(TimeSpan.FromSeconds(1)));
    }

    /// <summary>
    /// Finding 7: runtime data directories get an owner/SYSTEM/Administrators-only DACL. The
    /// inherited BUILTIN\Users:Modify rule (present on a Desktop portable copy) must be gone.
    /// </summary>
    [Fact]
    public void RuntimeDataDirectoriesDoNotGrantBuiltinUsersModify()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-acl-{Guid.NewGuid():N}");
        try
        {
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var owner = WindowsIdentity.GetCurrent().User;
            Assert.NotNull(owner);

            foreach (var name in new[] { "cache", "store" })
            {
                var path = Path.Combine(root, name);
                AppServices.EnsurePrivateDirectory(path);

                var rules = new DirectoryInfo(path).GetAccessControl()
                    .GetAccessRules(true, true, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>().ToArray();

                Assert.DoesNotContain(rules, rule =>
                    rule.AccessControlType == AccessControlType.Allow
                    && users.Equals(rule.IdentityReference)
                    && (rule.FileSystemRights & FileSystemRights.Modify) != 0);

                Assert.Contains(rules, rule =>
                    rule.AccessControlType == AccessControlType.Allow
                    && owner.Equals(rule.IdentityReference)
                    && rule.FileSystemRights.HasFlag(FileSystemRights.FullControl));
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void CreateRawAlertsDb(string path, string json)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE alert_settings (account TEXT PRIMARY KEY, settings TEXT NOT NULL);
            INSERT INTO alert_settings(account, settings) VALUES ('europe', $json);
            """;
        command.Parameters.AddWithValue("$json", json);
        command.ExecuteNonQuery();
    }
}
