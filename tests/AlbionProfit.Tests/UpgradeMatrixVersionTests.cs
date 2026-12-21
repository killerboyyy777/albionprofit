using AlbionProfit.App;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Regressions for the file-backed schema-version guard. A database written by a newer
/// build must be refused cleanly: the constructor disposes its connection before the
/// guard throws, so the file is not left locked and no -wal/-shm sidecars survive. The
/// legacy (0) and in-range versions must still open as before.
/// </summary>
public sealed class UpgradeMatrixVersionTests
{
    private static SqliteConnection Raw(string path) => new(
        new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());

    private static int ReadUserVersion(string path)
    {
        using var connection = Raw(path);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    [Fact]
    public void TooNewFileIsRefusedDisposesConnectionAndLeavesFileDeletable()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-upgrade-toonew-{Guid.NewGuid():N}.db");
        var wal = path + "-wal";
        var shm = path + "-shm";
        try
        {
            var tooNew = SqliteDatabase.CurrentSchemaVersion + 1;
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = "CREATE TABLE legacy(x INTEGER);";
                command.ExecuteNonQuery();
                command.CommandText = $"PRAGMA user_version = {tooNew};";
                command.ExecuteNonQuery();
            }
            Assert.Equal(tooNew, ReadUserVersion(path));

            // Default (WAL) pragma mode is the important case: the old ordering set WAL
            // before the guard, leaving -wal/-shm sidecars and an open handle behind.
            var exception = Assert.Throws<InvalidOperationException>(
                () => new SqliteDatabase(path));
            Assert.Contains(path, exception.Message);
            Assert.Contains("schema version", exception.Message);
            Assert.Contains(tooNew.ToString(), exception.Message);
            Assert.Contains(SqliteDatabase.CurrentSchemaVersion.ToString(), exception.Message);

            // The rejection must not leave a handle that keeps the file locked.
            File.Delete(path); // throws IOException if a connection is still open
            Assert.False(File.Exists(path));

            // No WAL sidecars should survive the refused open.
            Assert.False(File.Exists(wal));
            Assert.False(File.Exists(shm));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(wal);
            TryDelete(shm);
        }
    }

    [Fact]
    public async Task LegacyZeroFileIsStampedAndOpens()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-upgrade-legacy-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = "CREATE TABLE legacy(x INTEGER);";
                command.ExecuteNonQuery();
            }
            Assert.Equal(0, ReadUserVersion(path));

            await using (var db = new SqliteDatabase(path))
            {
                Assert.NotNull(db.Connection);
            }
            Assert.Equal(SqliteDatabase.CurrentSchemaVersion, ReadUserVersion(path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* best-effort cleanup */ }
    }
}
