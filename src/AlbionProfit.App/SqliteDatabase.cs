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
    /// <summary>
    /// Schema version stamped into <c>PRAGMA user_version</c> of every file-backed store.
    /// Version 1 is the first stamped version; a legacy database (0) is upgraded to it
    /// on open. Bump this only when a store's on-disk shape changes incompatibly.
    /// </summary>
    public const int CurrentSchemaVersion = 1;

    private static readonly ConcurrentDictionary<SqliteDatabase, byte> Registry = new();

    /// <summary>
    /// Process-wide gate for registry membership. Registration (in the constructor),
    /// removal (in <see cref="DisposeAsync"/>) and the final snapshot + archive phase of a
    /// backup all take this gate. It closes the window where a store could register after
    /// Backup enumerated <see cref="SnapshotAll"/>'s registry keys but before the zip was
    /// sealed: such a store now waits for the gate instead of being omitted from the
    /// archive or captured as a torn raw copy.
    /// </summary>
    internal static readonly object RegistrationGate = new();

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

        if (!isMemory)
        {
            // Central downgrade guard: every store composes this class, so every
            // file-backed database is protected without touching any store file.
            // Run it immediately after open, BEFORE the WAL pragmas (which create
            // -wal/-shm sidecars) and BEFORE registry registration. When a too-new
            // file is refused, dispose the connection before rethrowing so the
            // failed constructor leaves no open handle or sidecar locking the file.
            try
            {
                EnsureSchemaVersion();
            }
            catch
            {
                Connection.Dispose();
                throw;
            }
        }

        if (!isMemory && pragmaMode != SqlitePragmaMode.None)
        {
            using var pragma = Connection.CreateCommand();
            pragma.CommandText = pragmaMode == SqlitePragmaMode.WalNormal
                ? "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;"
                : "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
            try
            {
                pragma.ExecuteNonQuery();
            }
            catch
            {
                // Setting WAL writes the file header; on a read-only database it fails
                // and would otherwise leave the freshly opened connection undisposed,
                // keeping the file (and any -wal/-shm sidecars) locked until GC.
                Connection.Dispose();
                throw;
            }
        }

        if (!isMemory)
        {
            lock (RegistrationGate)
            {
                Registry.TryAdd(this, 0);
                _registered = true;
            }
        }
    }

    /// <summary>
    /// Enforces the central <c>PRAGMA user_version</c> contract on a file-backed database:
    /// 0 (legacy) is stamped to <see cref="CurrentSchemaVersion"/>, a version between 1 and
    /// current is left alone (no forced upgrade), and a newer version is refused with a
    /// clear exception rather than letting an older build write into an incompatible shape
    /// (e.g. an ON CONFLICT target that no longer matches the table's PRIMARY KEY).
    /// No-op for in-memory databases. Idempotent, so a store may also call it from its
    /// migration entry point for an explicit guard at that boundary.
    /// </summary>
    public void EnsureSchemaVersion()
    {
        if (string.Equals(_path, ":memory:", StringComparison.Ordinal)) return;

        using var command = Connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        var found = Convert.ToInt32(command.ExecuteScalar());
        if (found > CurrentSchemaVersion)
            throw new InvalidOperationException(
                $"Database '{_path}' requires schema version {found}, but this build of " +
                $"AlbionProfit only supports up to version {CurrentSchemaVersion}. " +
                "Refusing to open it for writing; update AlbionProfit before using this database.");

        if (found == 0)
        {
            command.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion}";
            command.ExecuteNonQuery();
        }
        // 1..CurrentSchemaVersion: leave it; no forced upgrade needed.
    }

    public SqliteConnection Connection { get; }

    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>Full path of the backing file, or <c>:memory:</c> for in-memory stores.</summary>
    public string DatabasePath => _path;

    private bool IsInMemory => string.Equals(_path, ":memory:", StringComparison.Ordinal);

    public SqliteCommand CreateCommand() => Connection.CreateCommand();

    /// <summary>
    /// Writes a consistent, self-contained snapshot of this database to
    /// <paramref name="targetPath"/> using SQLite's <c>VACUUM INTO</c>. The store's
    /// gate is held for the whole operation, so no reader or writer can touch the
    /// connection mid-vacuum. Unlike a raw file copy this produces a standalone
    /// database with no <c>-wal</c>/<c>-shm</c> sidecars, even while the store is open.
    /// </summary>
    public void VacuumInto(string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        if (IsInMemory) return; // no durable file to snapshot

        var target = Path.GetFullPath(targetPath);
        var parent = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        // VACUUM INTO refuses to overwrite an existing file.
        if (File.Exists(target)) File.Delete(target);

        if (!Gate.Wait(TimeSpan.FromSeconds(60)))
            throw new TimeoutException($"Timed out waiting for the gate of '{Path.GetFileName(_path)}' to take a snapshot.");
        try
        {
            using var command = Connection.CreateCommand();
            // VACUUM INTO does not accept a bound parameter on every SQLite build we
            // ship, so escape the path as a SQL string literal instead.
            var literal = target.Replace("'", "''", StringComparison.Ordinal);
            command.CommandText = $"VACUUM INTO '{literal}'";
            command.ExecuteNonQuery();
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Snapshots every open file-backed store whose database lives under
    /// <paramref name="sourceDirectory"/> into <paramref name="snapshotDirectory"/>,
    /// preserving each store's relative path. Returns the number of snapshots written.
    /// Stores outside the source tree (and in-memory stores) are ignored.
    /// </summary>
    public static int SnapshotAll(string snapshotDirectory, string sourceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);

        var root = Path.GetFullPath(sourceDirectory);
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        var written = 0;
        foreach (var database in Registry.Keys)
        {
            if (database.IsInMemory) continue;
            var full = Path.GetFullPath(database._path);
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var relative = Path.GetRelativePath(root, full);
            database.VacuumInto(Path.Combine(snapshotDirectory, relative));
            written++;
        }
        return written;
    }

    /// <summary>
    /// True when <paramref name="path"/> is the backing file of an open, file-backed
    /// store in the process-wide registry. Backup staging uses this to avoid raw-copying
    /// a live database: its committed frames may still sit in a <c>-wal</c> sidecar that
    /// is deliberately skipped, so it must be captured with <see cref="SnapshotAll"/>
    /// instead. Closed/unregistered databases are unaffected and stay raw-copied.
    /// </summary>
    internal static bool IsRegisteredFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        string full;
        try { full = Path.GetFullPath(path); }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }

        foreach (var database in Registry.Keys)
        {
            if (database.IsInMemory) continue;
            string registered;
            try { registered = Path.GetFullPath(database._path); }
            catch (ArgumentException) { continue; }
            catch (NotSupportedException) { continue; }
            if (string.Equals(registered, full, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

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
        if (_registered)
        {
            lock (RegistrationGate)
                Registry.TryRemove(this, out _);
        }
        Connection.Dispose();
        Gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
