using System.IO.Compression;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Confirmation tests for backup/restore findings 1, 2, 5 and 11.
///
/// 1/2 - a live store is snapshotted with VACUUM INTO under its own gate, so backup
///       works while the store is open and the zip holds only consistent DB files
///       (never -wal/-shm sidecars). Restore discards sidecar entries.
/// 5    - restore refuses the live store directory (or a parent) and swaps a staged
///       copy in atomically, rolling back on any failure.
/// 11   - restore rejects NTFS alternate-data-stream names and oversized entries.
/// </summary>
public sealed class ConfirmBackupTests
{
    private static string NewRoot(string tag) =>
        Path.Combine(Path.GetTempPath(), $"ap-confirm-{tag}-" + Guid.NewGuid().ToString("N"));

    private static void Cleanup(string root)
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* temp cleanup is best effort */ }
    }

    // ---- Findings 1 & 2: backup while writing, snapshot-only zip -------------------------

    [Fact]
    public async Task BackupSucceedsWhileJournalStoreIsOpenAndWriting()
    {
        var root = NewRoot("write");
        var store = Path.Combine(root, "store");
        var zip = Path.Combine(root, "backup.zip");
        Directory.CreateDirectory(store);
        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        BackupService.LiveStoreDirectoryProvider = static () => "";
        try
        {
            await using var journal = new JournalStore(Path.Combine(store, "journal.db"));
            // Commit a few rows first so the snapshot is guaranteed to contain data,
            // then keep writing concurrently while the backup runs.
            for (var i = 0; i < 3; i++)
                await journal.AddAsync(new NewJournalEntry(
                    DateTimeOffset.UtcNow, $"seed-{i}", "Flip", "T8_BOW",
                    ProfitBasis.Realized, 1, 1000 + i, 900, ""), "Hero", $"seed-{i}");

            using var cts = new CancellationTokenSource();
            var writer = Task.Run(async () =>
            {
                try
                {
                    for (var i = 0; i < 2000 && !cts.IsCancellationRequested; i++)
                    {
                        await journal.AddAsync(new NewJournalEntry(
                            DateTimeOffset.UtcNow, $"session-{i}", "Flip", "T8_BOW",
                            ProfitBasis.Realized, 1, 1000 + i, 900, ""),
                            "Hero", $"session-{i}", cts.Token);
                        await Task.Delay(1, cts.Token);
                    }
                }
                catch (OperationCanceledException) { /* expected when backup finishes */ }
            });

            // The raw journal.db is locked for writing; the old CreateEntryFromFile copy
            // failed here. The snapshot path waits on the store gate and succeeds.
            var archived = BackupService.Backup(zip, store);
            cts.Cancel();
            await writer;

            Assert.True(File.Exists(zip));
            Assert.True(archived >= 1, $"Expected a snapshot to be archived, got {archived}.");
            using var archive = ZipFile.OpenRead(zip);
            var names = archive.Entries.Select(e => e.FullName).ToArray();
            Assert.Contains("journal.db", names);
            Assert.DoesNotContain(names, n => n.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
                || n.EndsWith("-shm", StringComparison.OrdinalIgnoreCase));
            var snapshot = Assert.Single(archive.Entries, e => e.FullName == "journal.db");
            Assert.True(snapshot.Length > 0, "The consistent snapshot must not be empty.");

            // The snapshot is a standalone database that reopens on its own.
            var reopened = Path.Combine(root, "reopened");
            Directory.CreateDirectory(reopened);
            snapshot.ExtractToFile(Path.Combine(reopened, "journal.db"), overwrite: true);
            await using var verify = new JournalStore(Path.Combine(reopened, "journal.db"));
            var summary = await verify.GetSummaryAsync(JournalPeriod.All, cancellationToken: CancellationToken.None);
            Assert.True(summary.Entries > 0, "The snapshot must contain the committed writes.");
        }
        finally
        {
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            Cleanup(root);
        }
    }

    [Fact]
    public async Task BackupContainsOnlySnapshotsNoSidecarsAndRestoreIgnoresSidecars()
    {
        var root = NewRoot("sidecars");
        var store = Path.Combine(root, "store");
        var fresh = Path.Combine(root, "fresh");
        var zip = Path.Combine(root, "backup.zip");
        Directory.CreateDirectory(store);
        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        BackupService.LiveStoreDirectoryProvider = static () => "";
        try
        {
            await using (var watchlist = new WatchlistStore(Path.Combine(store, "watchlist.db")))
                await watchlist.AddAsync("T8_BOW");

            // Simulate WAL sidecars left beside a live store.
            await File.WriteAllTextAsync(Path.Combine(store, "watchlist.db-wal"), "wal");
            await File.WriteAllTextAsync(Path.Combine(store, "watchlist.db-shm"), "shm");
            await File.WriteAllTextAsync(Path.Combine(store, "note.txt"), "keep me");

            BackupService.Backup(zip, store);
            using (var archive = ZipFile.OpenRead(zip))
            {
                var names = archive.Entries.Select(e => e.FullName).ToArray();
                Assert.Contains("watchlist.db", names);
                Assert.Contains("note.txt", names);
                Assert.DoesNotContain(names, n => n.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
                    || n.EndsWith("-shm", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(names, n => n.Contains(':', StringComparison.Ordinal));
            }

            // Add sidecar entries to the archive; restore must discard them.
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
            {
                foreach (var sidecar in new[] { "watchlist.db-wal", "watchlist.db-shm" })
                {
                    var entry = archive.CreateEntry(sidecar);
                    using var stream = entry.Open();
                    using var writer = new StreamWriter(stream);
                    await writer.WriteAsync("sidecar");
                }
            }

            var restored = BackupService.Restore(zip, fresh);
            Assert.True(File.Exists(Path.Combine(fresh, "watchlist.db")));
            Assert.False(File.Exists(Path.Combine(fresh, "watchlist.db-wal")));
            Assert.False(File.Exists(Path.Combine(fresh, "watchlist.db-shm")));
            Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(fresh, "note.txt")));
            Assert.True(restored >= 2);
        }
        finally
        {
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            Cleanup(root);
        }
    }

    // ---- Finding 5: live-store guard and atomic rollback ----------------------------------

    [Fact]
    public async Task RestoreRejectsLiveStoreAndRollsBackOnMidFailure()
    {
        var root = NewRoot("rollback");
        var store = Path.Combine(root, "store");
        var live = Path.Combine(root, "live", "store");
        var zip = Path.Combine(root, "backup.zip");
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(store);
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(live, "keep.db"), "live-original");
        await File.WriteAllTextAsync(Path.Combine(target, "keep.db"), "original");

        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        try
        {
            await using (var watchlist = new WatchlistStore(Path.Combine(store, "watchlist.db")))
                await watchlist.AddAsync("T8_BOW");
            BackupService.Backup(zip, store);

            // Both the live store dir and one of its ancestors are refused.
            BackupService.LiveStoreDirectoryProvider = () => live;
            Assert.Throws<InvalidOperationException>(() => BackupService.Restore(zip, live));
            Assert.Throws<InvalidOperationException>(() => BackupService.Restore(zip, Path.Combine(root, "live")));
            Assert.Equal("live-original", await File.ReadAllTextAsync(Path.Combine(live, "keep.db")));

            // A failure after staging but before the swap leaves the original intact
            // and leaves no extracted files behind.
            BackupService.LiveStoreDirectoryProvider = static () => "";
            BackupService.BeforeSwapHook = () => throw new IOException("simulated disk failure");
            var thrown = Assert.Throws<IOException>(() => BackupService.Restore(zip, target));
            Assert.Contains("simulated disk failure", thrown.Message, StringComparison.Ordinal);
            BackupService.BeforeSwapHook = null;

            Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(target, "keep.db")));
            Assert.False(File.Exists(Path.Combine(target, "watchlist.db")));
            Assert.DoesNotContain(Directory.EnumerateDirectories(root),
                d => Path.GetFileName(d).Contains(".albion-restore", StringComparison.Ordinal));

            // A corrupt/incomplete archive (no DB files) also rolls back and stages nothing.
            var badZip = Path.Combine(root, "bad.zip");
            using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("readme.txt");
                using var stream = entry.Open();
                using var writer = new StreamWriter(stream);
                await writer.WriteAsync("no databases here");
            }
            var invalid = Assert.Throws<InvalidDataException>(() => BackupService.Restore(badZip, target));
            Assert.Contains("database", invalid.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(target, "keep.db")));
        }
        finally
        {
            BackupService.BeforeSwapHook = null;
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            Cleanup(root);
        }
    }

    // ---- Finding 11: ADS names and zip bombs ----------------------------------------------

    [Fact]
    public void RestoreRejectsAdsNamesAndOversizedEntries()
    {
        var root = NewRoot("unsafe");
        var zipAds = Path.Combine(root, "ads.zip");
        var zipBig = Path.Combine(root, "big.zip");
        var targetAds = Path.Combine(root, "restored-ads");
        var targetBig = Path.Combine(root, "restored-big");
        Directory.CreateDirectory(root);

        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        var oldMax = BackupService.MaxTotalUncompressedBytes;
        BackupService.LiveStoreDirectoryProvider = static () => "";
        try
        {
            using (var archive = ZipFile.Open(zipAds, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("journal.db:evil");
                using var stream = entry.Open();
                using var writer = new StreamWriter(stream);
                writer.Write("alternate data stream");
            }
            var ads = Assert.Throws<InvalidDataException>(() => BackupService.Restore(zipAds, targetAds));
            Assert.Contains("unsafe path", ads.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(targetAds));

            using (var archive = ZipFile.Open(zipBig, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("journal.db");
                using var stream = entry.Open();
                var buffer = new byte[4096]; // 64 * 4096 = 256 KiB uncompressed
                for (var i = 0; i < 64; i++) stream.Write(buffer);
            }
            BackupService.MaxTotalUncompressedBytes = 1024;
            var bomb = Assert.Throws<InvalidDataException>(() => BackupService.Restore(zipBig, targetBig));
            Assert.Contains("maximum allowed", bomb.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(targetBig));
        }
        finally
        {
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            BackupService.MaxTotalUncompressedBytes = oldMax;
            Cleanup(root);
        }
    }
}
