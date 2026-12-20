using System.Collections.Concurrent;
using AlbionProfit.App.Capture;
using Microsoft.Data.Sqlite;

namespace AlbionProfit.App;

/// <summary>
/// Which pragmas a file-backed database gets on open. Stores must keep the exact
/// set they had before the shared module: most run in WAL with synchronous=NORMAL,
/// some in WAL without it, and the lifecycle settings database historically set
/// no pragmas at all. <see cref="None"/> also covers in-memory databases.
/// </summary>
public enum SqlitePragmaMode
{
    /// <summary>No pragmas at all.</summary>
    None,

    /// <summary>PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;</summary>
    Wal,

    /// <summary>PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;</summary>
    WalNormal
}

/// <summary>
/// One connection and one gate shared by a single store, plus a process-wide
/// registry of file-backed databases so shutdown can checkpoint every live store
/// without a hard-coded list of filenames.
/// </summary>
public sealed class SqliteDatabase : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<SqliteDatabase, byte> Registry = new();

    private readonly string _path;
    private readonly bool _registered;

    public SqliteDatabase(string databasePath, SqlitePragmaMode pragmaMode = SqlitePragmaMode.WalNormal)
    {
        _path = databasePath;

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        };
        Connection = new SqliteConnection(builder.ToString());
        Connection.Open();

        var isMemory = string.Equals(databasePath, ":memory:", StringComparison.Ordinal);
        if (!isMemory && pragmaMode != SqlitePragmaMode.None)
        {
            using var pragma = Connection.CreateCommand();
            pragma.CommandText = pragmaMode == SqlitePragmaMode.WalNormal
                ? "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;"
                : "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }

        if (!isMemory)
        {
            Registry.TryAdd(this, 0);
            _registered = true;
        }
    }

    public SqliteConnection Connection { get; }

    public SemaphoreSlim Gate { get; } = new(1, 1);

    public SqliteCommand CreateCommand() => Connection.CreateCommand();

    /// <summary>The existing PRAGMA table_info helper shared by the schema migrations.</summary>
    public bool HasColumn(string table, string column)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (string.Equals(reader.GetString(1), column, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Forces this database's WAL data into the main database file.</summary>
    public void Checkpoint() => CheckpointFile(_path, typeof(SqliteDatabase));

    /// <summary>
    /// Runs WAL checkpoint and reads its (busy, log, checkpointed) result. ExecuteNonQuery
    /// silently discarded a busy result, so a live reader could lose the last WAL frames.
    /// </summary>
    internal static void CheckpointFile(string path, Type owner)
    {
        if (!File.Exists(path)) return;
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            long busy;
            using (var reader = command.ExecuteReader())
                busy = reader.Read() ? reader.GetInt64(0) : -1;
            if (busy == 0) return;
            CaptureLog.WriteWarn(owner,
                $"WAL checkpoint on {Path.GetFileName(path)} was busy (busy={busy}, attempt {attempt}); retrying.");
            if (attempt < 3) Thread.Sleep(50);
        }
        CaptureLog.WriteWarn(owner,
            $"WAL checkpoint on {Path.GetFileName(path)} stayed busy after 3 attempts; some WAL data may remain.");
    }

    /// <summary>Checkpoints every file-backed database that is still open.</summary>
    public static void CheckpointAll()
    {
        foreach (var database in Registry.Keys)
            database.Checkpoint();
    }

    public ValueTask DisposeAsync()
    {
        if (_registered) Registry.TryRemove(this, out _);
        Connection.Dispose();
        Gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
