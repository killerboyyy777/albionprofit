namespace AlbionProfit.App.Services;

/// <summary>Forces WAL data into the main database files before shutdown.</summary>
public static class SqliteCheckpoint
{
    public static void Flush(string path) => SqliteDatabase.CheckpointFile(path, typeof(SqliteCheckpoint));
}
