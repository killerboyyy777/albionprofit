using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Services;

/// <summary>
/// Per-install capture-at-launch preference. Independent of the opt-in game
/// lifecycle automation. Defaults to ON so capture is active from the first start.
/// </summary>
public sealed class CaptureSettings
{
    public bool StartCapture { get; set; } = true;
}

public interface ICaptureSettingsStore
{
    Task<CaptureSettings> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(CaptureSettings settings, CancellationToken cancellationToken = default);
}

public sealed class CaptureSettingsStore : ICaptureSettingsStore, IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CaptureSettingsStore(string databasePath)
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        }.ToString());
        _connection.Open();
        if (!string.Equals(databasePath, ":memory:", StringComparison.Ordinal))
        {
            using var pragma = _connection.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }
        using var create = _connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS capture_settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                start_capture INTEGER NOT NULL DEFAULT 1
            );
            INSERT OR IGNORE INTO capture_settings(id) VALUES (1);
            """;
        create.ExecuteNonQuery();
    }

    public async Task<CaptureSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "SELECT start_capture FROM capture_settings WHERE id = 1";
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return new CaptureSettings { StartCapture = value is not long enabled || enabled != 0 };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(CaptureSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "UPDATE capture_settings SET start_capture = $enabled WHERE id = 1";
            command.Parameters.AddWithValue("$enabled", settings.StartCapture ? 1 : 0);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        _connection.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
