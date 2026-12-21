using System.IO.Compression;
using AlbionProfit.App;
using AlbionProfit.App.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Confirmation tests for the two residual backup findings:
///
/// 1 - a store registered after the previous "last" SnapshotAll is still captured: a
///     final snapshot pass runs immediately before the archive is opened, replacing any
///     raw copy (whose WAL was skipped) with a consistent snapshot.
/// 2 - staged validation uses a bounded, size-scaled timeout and never reports a
///     transient busy/locked/timeout as "not a valid SQLite database".
/// </summary>
public sealed class ConfirmBackupRaceTests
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
        Path.Combine(Path.GetTempPath(), $"ap-confirm-race-{tag}-" + Guid.NewGuid().ToString("N"));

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

    // ---- Finding 1: final snapshot pass ----------------------------------------------------

    [Fact]
    public async Task FinalSnapshotCapturesStoreRegisteredAfterSecondSnapshot()
    {
        var root = NewRoot("final");
        var store = Path.Combine(root, "store");
        var zip = Path.Combine(root, "backup.zip");
        Directory.CreateDirectory(store);

        // A closed (unregistered) database that exists before backup: staging raw-copies
        // it, and its main file holds only the "raw" row.
        var latePath = Path.Combine(store, "late.db");
        using (var raw = new SqliteConnection(
                   new SqliteConnectionStringBuilder { DataSource = latePath, Pooling = false }.ToString()))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = "CREATE TABLE T(V TEXT); INSERT INTO T(V) VALUES ('raw');";
            command.ExecuteNonQuery();
        }
        Assert.False(SqliteDatabase.IsRegisteredFile(latePath));

        var oldProvider = BackupService.LiveStoreDirectoryProvider;
        var oldHook = BackupService.BeforeFinalSnapshotHook;
        SqliteDatabase? late = null;
        BackupService.LiveStoreDirectoryProvider = static () => "";
        try
        {
            // The hook runs after the second SnapshotAll and immediately before the final
            // one. Registering the store here used to leave it absent from the archive.
            BackupService.BeforeFinalSnapshotHook = () =>
            {
                late = new SqliteDatabase(latePath);
                using var command = late.CreateCommand();
                // WAL mode keeps this committed row in the -wal sidecar, which a raw copy
                // would skip. Only a snapshot taken after this point can include it.
                command.CommandText = "INSERT INTO T(V) VALUES ('committed-after-second-snapshot');";
                command.ExecuteNonQuery();
                Assert.True(SqliteDatabase.IsRegisteredFile(late.DatabasePath));
            };

            BackupService.Backup(zip, store);

            using var archive = ZipFile.OpenRead(zip);
            var names = archive.Entries.Select(e => e.FullName).ToArray();
            Assert.Contains("late.db", names);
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
            check.CommandText = "SELECT V FROM T ORDER BY V;";
            var values = new List<string>();
            using (var reader = check.ExecuteReader())
                while (reader.Read()) values.Add(reader.GetString(0));
            Assert.Contains("raw", values);
            Assert.Contains("committed-after-second-snapshot", values);
        }
        finally
        {
            BackupService.BeforeFinalSnapshotHook = oldHook;
            BackupService.LiveStoreDirectoryProvider = oldProvider;
            if (late is not null) await late.DisposeAsync();
            Cleanup(root);
        }
    }

    // ---- Finding 2: scaled timeout ----------------------------------------------------------

    [Fact]
    public void ValidationTimeoutScalesWithFileSizeAndIsBounded()
    {
        const long mib = 1024L * 1024;
        const long gib = 1024L * mib;

        // Math.Max(30, bytes / 10 MiB * 5), capped at 300 seconds.
        Assert.Equal(30, BackupService.ValidationTimeoutSeconds(0));
        Assert.Equal(30, BackupService.ValidationTimeoutSeconds(60 * mib));
        Assert.Equal(35, BackupService.ValidationTimeoutSeconds(70 * mib));
        Assert.Equal(50, BackupService.ValidationTimeoutSeconds(100 * mib));
        Assert.Equal(300, BackupService.ValidationTimeoutSeconds(gib)); // 510 -> capped
        Assert.Equal(300, BackupService.ValidationTimeoutSeconds(long.MaxValue));

        var source = File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App", "Services", "BackupService.cs"));
        Assert.Contains("DefaultTimeout = timeout", source);
        Assert.Contains("CommandTimeout = timeout", source);
        Assert.DoesNotContain("CommandTimeout = 5", source);
    }

    // ---- Finding 2: transient failure is not corruption -------------------------------------

    [Fact]
    public void TimeoutIsNotReportedAsCorruption()
    {
        // The catch filter classifies only genuine format errors as corruption.
        Assert.True(BackupService.IsValidationCorruption(new SqliteException("corrupt", 11)));
        Assert.True(BackupService.IsValidationCorruption(new SqliteException("not a database", 26)));
        Assert.False(BackupService.IsValidationCorruption(new SqliteException("busy", 5)));

        Assert.True(BackupService.IsTransientValidationFailure(new SqliteException("busy", 5)));
        Assert.True(BackupService.IsTransientValidationFailure(new SqliteException("locked", 6)));
        Assert.True(BackupService.IsTransientValidationFailure(new TimeoutException("timed out")));
        Assert.False(BackupService.IsTransientValidationFailure(new SqliteException("corrupt", 11)));
        Assert.False(BackupService.IsTransientValidationFailure(new SqliteException("not a database", 26)));
        Assert.False(BackupService.IsTransientValidationFailure(new OperationCanceledException()));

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
            // Inject a busy failure at the exact point quick_check would run: a good DB
            // that is temporarily unavailable must not be rejected as corrupt.
            BackupService.BeforeValidationCheckHook = _ =>
                throw new SqliteException("database is locked", 5);

            // Exhausted transient failures are IOException; InvalidDataException is reserved
            // for genuine format corruption so the UI can tell the two apart.
            var thrown = Assert.Throws<IOException>(() => BackupService.Restore(zip, target));
            Assert.DoesNotContain("not a valid SQLite database", thrown.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("transient", thrown.Message, StringComparison.OrdinalIgnoreCase);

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
}
