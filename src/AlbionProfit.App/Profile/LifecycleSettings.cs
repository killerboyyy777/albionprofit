using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Profile;

/// <summary>All three lifecycle options are opt-in and default to off.</summary>
public sealed class LifecycleSettings
{
    private bool _closeWithGame;

    public bool StartWithGame { get; set; }

    /// <summary>Coerced at assignment: closing with the game requires starting with it.</summary>
    public bool CloseWithGame
    {
        get => _closeWithGame && StartWithGame;
        set => _closeWithGame = value && StartWithGame;
    }

    public bool StartAtLogin { get; set; }
}

public interface ILifecycleSettingsStore
{
    Task<LifecycleSettings> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(LifecycleSettings settings, CancellationToken cancellationToken = default);
}

public sealed class LifecycleSettingsStore : ILifecycleSettingsStore, IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public LifecycleSettingsStore(string databasePath)
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        }.ToString());
        _connection.Open();
        using var create = _connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS lifecycle_settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                start_with_game INTEGER NOT NULL DEFAULT 0,
                close_with_game INTEGER NOT NULL DEFAULT 0,
                start_at_login INTEGER NOT NULL DEFAULT 0
            );
            INSERT OR IGNORE INTO lifecycle_settings(id) VALUES (1);
            """;
        create.ExecuteNonQuery();
    }

    public async Task<LifecycleSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT start_with_game, close_with_game, start_at_login FROM lifecycle_settings WHERE id = 1;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return new LifecycleSettings();
            return new LifecycleSettings
            {
                StartWithGame = reader.GetInt64(0) != 0,
                CloseWithGame = reader.GetInt64(1) != 0,
                StartAtLogin = reader.GetInt64(2) != 0
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(LifecycleSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                UPDATE lifecycle_settings SET
                    start_with_game = $start, close_with_game = $close, start_at_login = $login
                WHERE id = 1;
                """;
            command.Parameters.AddWithValue("$start", settings.StartWithGame ? 1 : 0);
            command.Parameters.AddWithValue("$close", settings.CloseWithGame && settings.StartWithGame ? 1 : 0);
            command.Parameters.AddWithValue("$login", settings.StartAtLogin ? 1 : 0);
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
