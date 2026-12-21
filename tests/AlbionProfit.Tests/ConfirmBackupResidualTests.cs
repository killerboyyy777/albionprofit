using System.IO.Compression;
using System.Text;
using AlbionProfit.App;
using AlbionProfit.App.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Residual backup/restore findings 1, 2 and 3.
///
/// 1 - a store registered after the initial SnapshotAll is snapshotted (not raw-copied
///     with its WAL skipped); closed/unregistered databases stay raw-copied.
/// 2 - restore runs PRAGMA quick_check on every staged *.db before the swap, so a
///     CRC-valid but corrupt database is rejected and the target stays intact.
/// 3 - a swap interrupted between the two Directory.Move calls leaves a recovery
///     marker; RecoverPendingSwap() finishes it and leaves a consistent directory.
/// </summary>
public sealed class ConfirmBackupResidualTests
{
    private static string NewRoot(string tag) =>
        Path.Combine(Path.GetTempPath(), $"ap-backup-residual-{tag}-" + Guid.NewGuid().ToString("N"));

    private static void Cleanup(string root)
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* temp cleanup is best effort */ }
    }

    private static SqliteConnection OpenReadOnly(string path) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());

    // ---- Finding 1 -----------------------------------------------------------------------

    [Fact]
    public async Task StoreRegisteredAfterInitialSnapshotIsSnapshottedNotRawCopied()
    {
        var root = NewRoot("late");
        var store = Path.Combine(root, "store");
        var zip = Path.Combine(root, "backup.zip");
        Directory.CreateDirectory(store);

        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        var oldHook = BackupService.AfterInitialSnapshotHook;
        SqliteDatabase? late = null;
        BackupService.LiveStoreDirectoryProvider = static () => "";
        try
        {
            // A closed (unregistered) database must still be raw-copied into the archive.
            var strayPath = Path.Combine(store, "stray.db");
            using (var raw = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = strayPath, Pooling = false }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = "CREATE TABLE T(V TEXT); INSERT INTO T(V) VALUES ('closed');";
                command.ExecuteNonQuery();
            }

            // Open a second store only after the backup's initial snapshot has run. Its
            // committed row lives in WAL, so a raw file copy would lose it.
            BackupService.AfterInitialSnapshotHook = () =>
            {
                late = new SqliteDatabase(Path.Combine(store, "late.db"));
                using var command = late.CreateCommand();
                command.CommandText = "CREATE TABLE T(V TEXT); INSERT INTO T(V) VALUES ('committed-after-snapshot');";
                command.ExecuteNonQuery();
                Assert.True(SqliteDatabase.IsRegisteredFile(late.DatabasePath));
                Assert.False(SqliteDatabase.IsRegisteredFile(strayPath));
            };

            BackupService.Backup(zip, store);

            using (var archive = ZipFile.OpenRead(zip))
            {
                var names = archive.Entries.Select(e => e.FullName).ToArray();
                Assert.Contains("late.db", names);
                Assert.Contains("stray.db", names); // unregistered DB kept as a raw copy
                Assert.DoesNotContain(names, n => n.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
                    || n.EndsWith("-shm", StringComparison.OrdinalIgnoreCase));

                var extracted = Path.Combine(root, "late-extracted.db");
                Assert.Single(archive.Entries, e => e.FullName == "late.db")
                    .ExtractToFile(extracted, overwrite: true);

                using var verify = OpenReadOnly(extracted);
                verify.Open();
                using var check = verify.CreateCommand();
                check.CommandText = "PRAGMA quick_check;";
                Assert.Equal("ok", Convert.ToString(check.ExecuteScalar()));
                check.CommandText = "SELECT V FROM T;";
                Assert.Equal("committed-after-snapshot", Convert.ToString(check.ExecuteScalar()));
            }
        }
        finally
        {
            BackupService.AfterInitialSnapshotHook = oldHook;
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            if (late is not null) await late.DisposeAsync();
            Cleanup(root);
        }
    }

    // ---- Finding 2 -----------------------------------------------------------------------

    [Fact]
    public void RestoreRejectsCrcValidCorruptDatabaseAndLeavesTargetUntouched()
    {
        var root = NewRoot("corrupt");
        var zip = Path.Combine(root, "corrupt.zip");
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.db"), "original");

        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        BackupService.LiveStoreDirectoryProvider = static () => "";
        try
        {
            // A normal zip entry has a valid CRC; only its contents are a corrupt DB.
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("journal.db");
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(
                    "this is not a sqlite database, but the zip CRC is valid"));
            }

            var thrown = Assert.Throws<InvalidDataException>(() => BackupService.Restore(zip, target));
            Assert.Contains("valid SQLite", thrown.Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal("original", File.ReadAllText(Path.Combine(target, "keep.db")));
            Assert.False(File.Exists(Path.Combine(target, "journal.db")));
            Assert.DoesNotContain(Directory.EnumerateDirectories(root),
                d => Path.GetFileName(d).Contains(".albion-restore", StringComparison.Ordinal));
        }
        finally
        {
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            Cleanup(root);
        }
    }

    // ---- Finding 3 -----------------------------------------------------------------------

    [Fact]
    public void InterruptedSwapLeavesMarkerAndRecoveryRestoresConsistentState()
    {
        var root = NewRoot("swap");
        var zip = Path.Combine(root, "backup.zip");
        var sourceDb = Path.Combine(root, "source", "app.db");
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceDb)!);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.db"), "original");

        using (var raw = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = sourceDb, Pooling = false }.ToString()))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = "CREATE TABLE T(V TEXT); INSERT INTO T(V) VALUES ('new-backup');";
            command.ExecuteNonQuery();
        }
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            archive.CreateEntryFromFile(sourceDb, "app.db", CompressionLevel.Optimal);

        // Start from a clean marker directory so this test owns every marker it sees.
        if (Directory.Exists(BackupService.PendingSwapDirectory))
            foreach (var stale in Directory.EnumerateFiles(BackupService.PendingSwapDirectory)) File.Delete(stale);

        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        var oldHook = BackupService.BetweenRenamesHook;
        BackupService.LiveStoreDirectoryProvider = static () => "";
        try
        {
            var markerSeenAtFailure = false;
            BackupService.BetweenRenamesHook = () =>
            {
                // At this point root was moved to previous, staging still holds the new
                // data, and the marker must already be on disk.
                markerSeenAtFailure = Directory.EnumerateFiles(
                    BackupService.PendingSwapDirectory, "*.json").Any();
                throw new IOException("simulated crash between the two renames");
            };

            var thrown = Assert.Throws<IOException>(() => BackupService.Restore(zip, target));
            Assert.Contains("simulated crash", thrown.Message, StringComparison.Ordinal);
            Assert.True(markerSeenAtFailure, "The recovery marker must precede the first rename.");

            var targetName = Path.GetFileName(target);
            var stranded = Directory.EnumerateDirectories(root, targetName + ".albion-restore*").ToArray();
            Assert.Equal(2, stranded.Length); // staging + previous
            Assert.False(Directory.Exists(target)); // crash left the target absent
            Assert.NotEmpty(Directory.EnumerateFiles(BackupService.PendingSwapDirectory, "*.json"));

            Assert.Equal(1, BackupService.RecoverPendingSwap());

            Assert.True(Directory.Exists(target));
            Assert.True(File.Exists(Path.Combine(target, "app.db")));
            Assert.DoesNotContain(Directory.EnumerateDirectories(root),
                d => Path.GetFileName(d).Contains(".albion-restore", StringComparison.Ordinal));
            Assert.Empty(Directory.EnumerateFiles(BackupService.PendingSwapDirectory, "*.json"));

            using var verify = OpenReadOnly(Path.Combine(target, "app.db"));
            verify.Open();
            using var check = verify.CreateCommand();
            check.CommandText = "PRAGMA quick_check;";
            Assert.Equal("ok", Convert.ToString(check.ExecuteScalar()));
            check.CommandText = "SELECT V FROM T;";
            Assert.Equal("new-backup", Convert.ToString(check.ExecuteScalar()));
        }
        finally
        {
            BackupService.BetweenRenamesHook = oldHook;
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            Cleanup(root);
        }
    }
}
