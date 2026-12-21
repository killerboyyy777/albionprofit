using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Sweep findings 3 and 9.
///
/// 3 (backup/restore): user data used to have only scattered per-module CSV exports.
/// A full backup now copies the whole store directory (checkpointed first) into one zip,
/// and restore extracts it into a fresh data directory. The round trip below populates
/// real stores on disk, erases them, restores into an empty directory and reloads the
/// same stores to prove character settings, watchlist and optimizer state survive.
///
/// 9 (AODP upload counters): FailedCount/DroppedCount were read only by tests. They are
/// surfaced through SettingsViewModel.UploadStatus and a one-line market-only notice
/// sits beside the UploadToAodp toggle. The toggle stays ON with the privacy rule intact.
/// </summary>
public sealed class SweepBackupTests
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

    private static int Occurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    // ---- Finding 3 ------------------------------------------------------------------------

    [Fact]
    public async Task Finding3_FullBackupRoundTripsCharacterWatchlistAndOptimizerState()
    {
        var root = Path.Combine(Path.GetTempPath(), "albionprofit-backup-" + Guid.NewGuid().ToString("N"));
        var sourceStore = Path.Combine(root, "source", "store");
        var freshStore = Path.Combine(root, "fresh", "store");
        var zip = Path.Combine(root, "backup.zip");
        Directory.CreateDirectory(sourceStore);
        Directory.CreateDirectory(freshStore);

        try
        {
            // Populate a few independent stores in the source data directory.
            await using (var profiles = new ProfileStore(Path.Combine(sourceStore, "profile.db")))
            {
                await profiles.SaveAccountAsync(new AccountSettings
                {
                    Server = "europe", Premium = true, DefaultTaxRate = 0.05
                });
                var hero = new CharacterProfile
                {
                    Name = "BackupHero", City = "Martlock", Premium = true,
                    Budget = 7_654_321, WalletSilver = 123_456
                };
                hero.SpecLevels["weapons"] = 4;
                await profiles.SaveCharacterAsync(hero);
                await profiles.SetActiveAsync("BackupHero");
            }

            await using (var watchlist = new WatchlistStore(Path.Combine(sourceStore, "watchlist.db")))
            {
                await watchlist.AddAsync("T8_BOW");
                await watchlist.AddRuleAsync(new WatchRule("BackupHero", "T8_BOW", 2, "Martlock", 1000, 0.15));
            }

            await using (var optimizer = new OptimizerStore(Path.Combine(sourceStore, "optimizer.db")))
            {
                await optimizer.SaveAsync("main", "BackupHero", new OptimizerWeights
                {
                    SilverPerHour = 0.5, Roi = 0.4, TopN = 9
                });
                await optimizer.SavePresetAsync("BackupPreset", new OptimizerWeights
                {
                    SilverPerHour = 0.6, TopN = 11
                });
            }

            // Journal is a durable store too; its DB file must be in the backup.
            await using (var journal = new JournalStore(Path.Combine(sourceStore, "journal.db")))
            {
                await journal.CloseStaleOpenSessionsAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            }
            // A non-DB runtime file in the store directory is copied as well.
            await File.WriteAllTextAsync(Path.Combine(sourceStore, "first-run.flag"), "done");

            var archived = BackupService.Backup(zip, sourceStore);
            Assert.True(File.Exists(zip));
            Assert.True(archived >= 4, $"Expected every store file to be archived, got {archived}.");

            // Erase the source: the restore must be self-contained.
            foreach (var file in Directory.GetFiles(sourceStore)) File.Delete(file);
            Assert.Empty(Directory.GetFiles(sourceStore));

            var restored = BackupService.Restore(zip, freshStore);
            Assert.Equal(archived, restored);

            await using var profiles2 = new ProfileStore(Path.Combine(freshStore, "profile.db"));
            var state = await profiles2.LoadStateAsync();
            Assert.Equal("europe", state.Account.Server);
            Assert.True(state.Account.Premium);
            Assert.Equal(0.05, state.Account.DefaultTaxRate, 4);

            var hero2 = Assert.Single(state.Characters);
            Assert.Equal("BackupHero", hero2.Name);
            Assert.Equal("Martlock", hero2.City);
            Assert.True(hero2.Premium);
            Assert.Equal(7_654_321, hero2.Budget);
            Assert.Equal(123_456, hero2.WalletSilver);
            Assert.Equal(4, hero2.SpecLevels.GetValueOrDefault("weapons"));

            await using var watchlist2 = new WatchlistStore(Path.Combine(freshStore, "watchlist.db"));
            Assert.Contains("T8_BOW", await watchlist2.ListAsync());
            var rule = Assert.Single(await watchlist2.ListRulesAsync("BackupHero"));
            Assert.Equal("T8_BOW", rule.ItemId);
            Assert.Equal(2, rule.Quality);
            Assert.Equal("Martlock", rule.City);
            Assert.Equal(1000, rule.MaxBuyPrice);

            await using var optimizer2 = new OptimizerStore(Path.Combine(freshStore, "optimizer.db"));
            var weights = await optimizer2.LoadAsync("main", "BackupHero");
            Assert.Equal(0.5, weights.SilverPerHour, 4);
            Assert.Equal(0.4, weights.Roi, 4);
            Assert.Equal(9, weights.TopN);
            var preset = Assert.Single(await optimizer2.ListPresetsAsync());
            Assert.Equal("BackupPreset", preset.Name);
            Assert.Equal(11, preset.Weights.TopN);

            // Journal and the flag file came along as part of the full backup.
            Assert.True(File.Exists(Path.Combine(freshStore, "journal.db")));
            Assert.Equal("done", await File.ReadAllTextAsync(Path.Combine(freshStore, "first-run.flag")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { /* temp cleanup is best effort */ }
        }
    }

    [Fact]
    public void Finding3_BackupCheckpointsRegisteredStoresAndArchivesWholeDirectory()
    {
        var service = Source("Services", "BackupService.cs");

        // Every registered store is checkpointed before the file copy, not a hard-coded
        // list of database names.
        Assert.Contains("SqliteDatabase.CheckpointAll();", service);
        Assert.Contains("ZipFile.Open(temporary, ZipArchiveMode.Create)", service);
        Assert.Contains("CreateEntryFromFile", service);
        Assert.Contains("ZipFile.OpenRead(backupZipPath)", service);
        // Restore is safe against zip-slip and never writes into the live store directly.
        Assert.Contains("unsafe path", service);
        Assert.Contains("Path.GetRelativePath(source, full)", service);
    }

    [Fact]
    public void Finding3_RestoreRejectsZipSlipEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), "albionprofit-zipslip-" + Guid.NewGuid().ToString("N"));
        var zip = Path.Combine(root, "evil.zip");
        Directory.CreateDirectory(root);
        try
        {
            using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("../outside.db");
                using var stream = entry.Open();
                using var writer = new StreamWriter(stream);
                writer.Write("should not escape");
            }

            var target = Path.Combine(root, "restored");
            var exception = Assert.Throws<InvalidDataException>(() => BackupService.Restore(zip, target));
            Assert.Contains("unsafe path", exception.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(root, "outside.db")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { /* temp cleanup is best effort */ }
        }
    }

    // ---- Finding 9 ------------------------------------------------------------------------

    [Fact]
    public void Finding9_UploadStatusSurfacesInjectedFailureAndDropCounts()
    {
        var vm = new SettingsViewModel(() => (3, 7), startTimer: false);
        Assert.Equal("AODP upload: 3 failed batches, 7 dropped orders.", vm.UploadStatus);
        Assert.Equal(SettingsViewModel.FormatUploadStatus(3, 7), vm.UploadStatus);

        var empty = new SettingsViewModel(() => (0, 0), startTimer: false);
        Assert.Equal("AODP upload: 0 failed batches, 0 dropped orders.", empty.UploadStatus);

        var changes = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.UploadStatus)) changes++;
        };
        vm.RefreshUploadStatus();
        Assert.Equal(1, changes);
    }

    [Fact]
    public void Finding9_SettingsShowsUploadStatusMarketOnlyNoticeAndKeepsDefaults()
    {
        var vm = Source("ViewModels", "SettingsViewModel.cs");
        Assert.Contains("public string UploadStatus", vm);
        Assert.Contains("FailedCount", vm);
        Assert.Contains("DroppedCount", vm);
        Assert.Contains("RefreshUploadStatus", vm);

        var view = Source("Views", "SettingsView.xaml");
        Assert.Contains("Text=\"{Binding UploadStatus}\"", view);
        Assert.Contains("Only market prices and orders are uploaded", view);
        Assert.Contains("IsChecked=\"{Binding UploadToAodp}\"", view);
        Assert.Contains("No character, wallet or personal data is sent.", view);
        Assert.Equal(1, Occurrences(view, "IsChecked=\"{Binding UploadToAodp}\""));

        // The counters are read from the live uploader, whose toggle still defaults ON.
        Assert.True(new AlbionProfit.App.Services.CaptureSettings().UploadToAodp);
    }
}
