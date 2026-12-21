using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Services;

/// <summary>
/// Age-based retention for captured events, history and closed journal sessions.
/// Retention is ON by default; KeepForever disables deletion. Open sessions and
/// market data are never pruned.
/// </summary>
public sealed class RetentionSettings
{
    public int Days { get; set; } = 365;

    public bool KeepForever { get; set; }
}

public interface IRetentionSettingsStore
{
    Task<RetentionSettings> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(RetentionSettings settings, CancellationToken cancellationToken = default);
}

public sealed class RetentionSettingsStore : IRetentionSettingsStore, IAsyncDisposable
{
    private readonly SqliteDatabase _db;

    /// <summary>
    /// True when this instance created retention.db. The file did not exist before the
    /// constructor opened it, which is the signal that an upgrade is seeing retention
    /// settings for the first time and must not prune legacy data without an opt in.
    /// </summary>
    public bool WasCreatedNow { get; }

    public RetentionSettingsStore(string databasePath)
    {
        WasCreatedNow = !File.Exists(databasePath);
        _db = new SqliteDatabase(databasePath, SqlitePragmaMode.WalNormal);
        using var create = _db.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS retention_settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                days INTEGER NOT NULL DEFAULT 365,
                keep_forever INTEGER NOT NULL DEFAULT 0
            );
            INSERT OR IGNORE INTO retention_settings(id) VALUES (1);
            """;
        create.ExecuteNonQuery();
    }

    public async Task<RetentionSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "SELECT days, keep_forever FROM retention_settings WHERE id = 1";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return new RetentionSettings();
            return new RetentionSettings
            {
                Days = reader.GetInt32(0),
                KeepForever = reader.GetInt64(1) != 0
            };
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task SaveAsync(RetentionSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "UPDATE retention_settings SET days = $days, keep_forever = $keep WHERE id = 1";
            command.Parameters.AddWithValue("$days", Math.Max(1, settings.Days));
            command.Parameters.AddWithValue("$keep", settings.KeepForever ? 1 : 0);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();
}
