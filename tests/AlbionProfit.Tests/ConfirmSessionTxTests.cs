using AlbionProfit.App.Journal;

using Microsoft.Data.Sqlite;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 4: StartSessionAsync used to write the session INSERT and the backfill_scanned
/// reset as separate autocommit statements. A crash between them left the session durable
/// but the marker stuck at '1', so late-resolvable rows were never healed. Both statements
/// now run in ONE transaction. These tests force a failure after the insert (through the
/// SessionInsertHook seam) and verify BOTH writes roll back, then verify a normal call
/// commits BOTH.
/// </summary>
public sealed class ConfirmSessionTxTests
{
    private static readonly DateTimeOffset Started =
        new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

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

    private static string NewDb() =>
        Path.Combine(Path.GetTempPath(), $"albionprofit-confirm-session-tx-{Guid.NewGuid():N}.db");

    private static void CleanupDb(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(path + suffix); }
            catch (IOException) { /* WAL handle may linger briefly */ }
    }

    /// <summary>Modern-shape journal with the terminal markers already set: buckets_built='1'
    /// keeps the constructor from scheduling a background rebuild, and backfill_scanned='1'
    /// is the value that must survive a rollback and flip to '0' on a committed insert.</summary>
    private static void CreateDb(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE journal_entries (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_ms INTEGER NOT NULL, ts_iso TEXT NOT NULL, session_id TEXT NOT NULL,
                character_name TEXT NOT NULL DEFAULT '', year INTEGER NOT NULL, month INTEGER NOT NULL,
                module TEXT NOT NULL, item_id TEXT NOT NULL DEFAULT '', basis TEXT NOT NULL,
                quantity REAL NOT NULL DEFAULT 0, revenue REAL NOT NULL DEFAULT 0, cost REAL NOT NULL DEFAULT 0,
                profit REAL NOT NULL, note TEXT NOT NULL DEFAULT '', kind TEXT NOT NULL DEFAULT 'manual',
                realized_silver REAL NOT NULL DEFAULT 0, projected_silver REAL NOT NULL DEFAULT 0,
                group_id TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE journal_sessions (
                character_name TEXT NOT NULL, session_id TEXT NOT NULL, started_utc TEXT NOT NULL,
                closed_utc TEXT, PRIMARY KEY(character_name, session_id)
            );
            CREATE INDEX ix_journal_sessions_session_id ON journal_sessions(session_id);
            CREATE TABLE journal_period_totals (
                period TEXT NOT NULL, period_key TEXT NOT NULL, basis TEXT NOT NULL,
                character_name TEXT NOT NULL DEFAULT '', entries INTEGER NOT NULL, profit REAL NOT NULL,
                revenue REAL NOT NULL, cost REAL NOT NULL, updated_ts_ms INTEGER NOT NULL,
                PRIMARY KEY(period, period_key, basis, character_name)
            );
            CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
            INSERT INTO journal_meta(name, value) VALUES ('backfill_scanned', '1');
            """;
        command.ExecuteNonQuery();
    }

    private static string? ReadMeta(string path, string name)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM journal_meta WHERE name = $name";
        command.Parameters.AddWithValue("$name", name);
        return command.ExecuteScalar() as string;
    }

    private static string? ReadSession(string path, string character, string session)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT session_id FROM journal_sessions WHERE character_name = $c AND session_id = $s";
        command.Parameters.AddWithValue("$c", character);
        command.Parameters.AddWithValue("$s", session);
        return command.ExecuteScalar() as string;
    }

    [Fact]
    public async Task FailureAfterInsertRollsBackBothSessionAndMarker()
    {
        var path = NewDb();
        try
        {
            CreateDb(path);

            // Simulate a crash after the session INSERT but before the marker reset. The
            // hook is scoped to this database path so no other store is disturbed.
            JournalStore.SessionInsertHook = db =>
            {
                if (string.Equals(db, path, StringComparison.Ordinal))
                    throw new InvalidOperationException("simulated crash after session insert");
            };
            try
            {
                await using var store = new JournalStore(path);
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => store.StartSessionAsync("Alice", "session-1", Started));
            }
            finally
            {
                JournalStore.SessionInsertHook = null;
            }

            // Both statements were in one transaction: neither the session nor the marker
            // change survived the failure.
            Assert.Null(ReadSession(path, "Alice", "session-1"));
            Assert.Equal("1", ReadMeta(path, "backfill_scanned"));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public async Task NormalSessionInsertCommitsBothSessionAndMarker()
    {
        var path = NewDb();
        try
        {
            CreateDb(path);
            JournalStore.SessionInsertHook = null;

            await using (var store = new JournalStore(path))
                await store.StartSessionAsync("Alice", "session-2", Started);

            // A successful call persists both the session row and the cleared marker.
            Assert.Equal("session-2", ReadSession(path, "Alice", "session-2"));
            Assert.Equal("0", ReadMeta(path, "backfill_scanned"));
        }
        finally
        {
            CleanupDb(path);
        }
    }

    [Fact]
    public void StartSessionUsesOneTransactionForInsertAndMarkerReset()
    {
        // Guard the design: StartSessionAsync itself must open one transaction, commit it,
        // and keep the INSERT OR IGNORE / marker-reset statements inside it.
        var source = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "AlbionProfit.App", "Journal", "JournalStore.cs"));
        var start = source.IndexOf("public async Task StartSessionAsync", StringComparison.Ordinal);
        var end = source.IndexOf("public Task CloseSessionAsync", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var method = source[start..end];
        Assert.Contains("using var transaction = _db.Connection.BeginTransaction();", method);
        Assert.Contains("command.Transaction = transaction;", method);
        Assert.Contains("transaction.Commit();", method);
        Assert.Contains("SessionInsertHook?.Invoke(_databasePath);", method);
        Assert.Contains("INSERT OR IGNORE INTO journal_sessions(character_name, session_id, started_utc)", method);
        Assert.Contains("INSERT OR IGNORE INTO journal_meta(name, value) VALUES ('backfill_scanned', '0');", method);
        Assert.Contains("UPDATE journal_meta SET value = '0' WHERE name = 'backfill_scanned';", method);
    }
}
