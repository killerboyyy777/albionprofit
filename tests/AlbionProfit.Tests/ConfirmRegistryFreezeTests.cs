using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using AlbionProfit.App;
using AlbionProfit.App.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Confirmation tests for two backup findings:
///
/// 1 - Backup holds <see cref="SqliteDatabase.RegistrationGate"/> across its final
///     SnapshotAll and the whole archive phase, so a store opened during that window
///     waits for the gate instead of being missed or captured as a torn raw copy.
/// 2 - transient validation exhaustion throws <see cref="IOException"/> (retryable),
///     while a genuine bad-format database still throws <see cref="InvalidDataException"/>.
/// </summary>
public sealed class ConfirmRegistryFreezeTests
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

    private static string NewRoot(string tag) =>
        Path.Combine(Path.GetTempPath(), $"ap-confirm-regfreeze-{tag}-" + Guid.NewGuid().ToString("N"));

    private static void Cleanup(string root)
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* temp cleanup is best effort */ }
    }

    // ---- Finding 1: registry gate freezes membership during the archive phase -------------

    [Fact]
    public async Task StoreOpeningDuringArchivePhaseWaitsForRegistryGate()
    {
        var root = NewRoot("gate");
        var store = Path.Combine(root, "store");
        var zip = Path.Combine(root, "backup.zip");
        Directory.CreateDirectory(store);

        SqliteDatabase? existing = null;
        SqliteDatabase? late = null;
        Task? backup = null;
        Task<SqliteDatabase>? registration = null;
        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        var oldHook = BackupService.InsideArchiveHook;
        using var inArchive = new ManualResetEventSlim(false);
        using var releaseArchive = new ManualResetEventSlim(false);

        try
        {
            // A store registered before the backup gives the archive a real snapshot and
            // proves the gated final SnapshotAll still does its job.
            existing = new SqliteDatabase(Path.Combine(store, "existing.db"));
            using (var command = existing.CreateCommand())
            {
                command.CommandText = "CREATE TABLE T(V TEXT); INSERT INTO T(V) VALUES ('before-backup');";
                command.ExecuteNonQuery();
            }

            var latePath = Path.Combine(store, "late.db");
            BackupService.LiveStoreDirectoryProvider = static () => "";

            BackupService.InsideArchiveHook = () =>
            {
                // Runs on the backup thread while it holds RegistrationGate. Attempt the
                // registration from ANOTHER thread so it must block on the shared gate.
                registration = Task.Run(() => new SqliteDatabase(latePath));
                inArchive.Set();
                // Never wait on `registration` here - that would deadlock. Wait only for
                // the test to confirm the registration is blocked, then let the archive
                // finish so the gate is released.
                Assert.True(releaseArchive.Wait(TimeSpan.FromSeconds(10)),
                    "Backup thread was not released from the archive phase.");
            };

            // Run Backup off the test thread so the hook can coordinate with the test.
            backup = Task.Run(() => BackupService.Backup(zip, store));

            Assert.True(inArchive.Wait(TimeSpan.FromSeconds(10)),
                "The inside-archive hook never ran.");
            Assert.NotNull(registration);
            Assert.False(registration!.IsCompleted,
                "Registration must wait while the backup holds the registry gate.");
            Assert.False(SqliteDatabase.IsRegisteredFile(latePath),
                "A store must not enter the registry during the archive phase.");

            // Let the archive seal. The gate is released only after the zip is complete.
            releaseArchive.Set();
            await backup;
            late = await registration!;

            Assert.True(SqliteDatabase.IsRegisteredFile(late.DatabasePath),
                "Registration must complete once the archive phase releases the gate.");

            using var archive = ZipFile.OpenRead(zip);
            var names = archive.Entries.Select(e => e.FullName).ToArray();
            Assert.Contains("existing.db", names);
            Assert.DoesNotContain("late.db", names); // it registered only after the zip was sealed
            Assert.DoesNotContain(names, n =>
                n.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
                || n.EndsWith("-shm", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            releaseArchive.Set(); // unblock the hook if the test failed before releasing it
            BackupService.InsideArchiveHook = oldHook;
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            if (backup is not null) try { await backup; } catch { /* observe for cleanup only */ }
            if (registration is not null) try { await registration; } catch { /* observe for cleanup only */ }
            if (late is not null) await late.DisposeAsync();
            if (existing is not null) await existing.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public void RegistrationGateIsSharedByRegistrationDisposalAndArchivePhase()
    {
        var sqlite = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "AlbionProfit.App", "SqliteDatabase.cs"));
        var backup = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "AlbionProfit.App", "Services", "BackupService.cs"));

        Assert.Contains("internal static readonly object RegistrationGate", sqlite);
        // Constructor registration and DisposeAsync removal both take the same gate.
        Assert.Equal(2, Regex.Matches(sqlite, @"lock \(RegistrationGate\)").Count);

        Assert.Contains("lock (SqliteDatabase.RegistrationGate)", backup);
        // The final SnapshotAll and the ZipArchive creation live inside that gated block.
        var gate = backup.IndexOf("lock (SqliteDatabase.RegistrationGate)", StringComparison.Ordinal);
        var finalSnapshot = backup.IndexOf("SqliteDatabase.SnapshotAll(snapshotRoot, source);",
            gate, StringComparison.Ordinal);
        var archiveOpen = backup.IndexOf("ZipFile.Open(temporary, ZipArchiveMode.Create)",
            gate, StringComparison.Ordinal);
        Assert.True(gate >= 0 && finalSnapshot > gate && archiveOpen > finalSnapshot,
            "Backup must hold the gate across both the final snapshot and archive creation.");
    }

    // ---- Finding 2: transient exhaustion is IOException, bad format is InvalidDataException

    [Fact]
    public void TransientValidationExhaustionThrowsIOException()
    {
        var root = NewRoot("transient");
        var zip = Path.Combine(root, "backup.zip");
        var target = Path.Combine(root, "target");
        var sourceDb = Path.Combine(root, "source", "app.db");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceDb)!);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.db"), "original");

        using (var raw = new SqliteConnection(
                   new SqliteConnectionStringBuilder { DataSource = sourceDb, Pooling = false }.ToString()))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = "CREATE TABLE T(V TEXT); INSERT INTO T(V) VALUES ('valid');";
            command.ExecuteNonQuery();
        }
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            archive.CreateEntryFromFile(sourceDb, "app.db", CompressionLevel.Optimal);

        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        var oldHook = BackupService.BeforeValidationCheckHook;
        BackupService.LiveStoreDirectoryProvider = static () => "";
        try
        {
            // A valid database that is temporarily busy must be reported as transient.
            BackupService.BeforeValidationCheckHook = _ =>
                throw new SqliteException("database is locked", 5);

            var thrown = Assert.Throws<IOException>(() => BackupService.Restore(zip, target));
            Assert.Contains("transient", thrown.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("not a valid SQLite database", thrown.Message,
                StringComparison.OrdinalIgnoreCase);
            Assert.IsType<SqliteException>(thrown.InnerException); // original cause preserved

            Assert.Equal("original", File.ReadAllText(Path.Combine(target, "keep.db")));
            Assert.False(File.Exists(Path.Combine(target, "app.db")));
        }
        finally
        {
            BackupService.BeforeValidationCheckHook = oldHook;
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            Cleanup(root);
        }
    }

    [Fact]
    public void GenuineBadFormatDatabaseStillThrowsInvalidDataException()
    {
        var root = NewRoot("badformat");
        var zip = Path.Combine(root, "bad.zip");
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.db"), "original");

        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        BackupService.LiveStoreDirectoryProvider = static () => "";
        try
        {
            // CRC-valid zip entry whose contents are not a SQLite database.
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
        }
        finally
        {
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            Cleanup(root);
        }
    }
}
