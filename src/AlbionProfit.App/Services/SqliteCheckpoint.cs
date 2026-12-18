using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Services;

/// <summary>Forces WAL data into the main database files before shutdown.</summary>
public static class SqliteCheckpoint
{
    public static void Flush(string path)
    {
        if (!File.Exists(path)) return;
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        command.ExecuteNonQuery();
    }
}
