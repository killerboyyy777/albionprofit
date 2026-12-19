using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Calc;

/// <summary>Optimizer weights per account/character plus named presets.</summary>
public sealed class OptimizerStore : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public OptimizerStore(string databasePath)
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
            CREATE TABLE IF NOT EXISTS optimizer_weights (
                account TEXT NOT NULL,
                character TEXT NOT NULL,
                weights TEXT NOT NULL,
                PRIMARY KEY (account, character)
            );
            CREATE TABLE IF NOT EXISTS optimizer_presets (
                name TEXT PRIMARY KEY,
                weights TEXT NOT NULL
            );
            """;
        create.ExecuteNonQuery();
    }

    public async Task<OptimizerWeights> LoadAsync(string account, string character, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "SELECT weights FROM optimizer_weights WHERE account = $a AND character = $c";
            command.Parameters.AddWithValue("$a", account);
            command.Parameters.AddWithValue("$c", character);
            var json = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            return json is null ? new OptimizerWeights() : Deserialize(json);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(string account, string character, OptimizerWeights weights, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO optimizer_weights(account, character, weights) VALUES ($a, $c, $w)
                ON CONFLICT(account, character) DO UPDATE SET weights = excluded.weights;
                """;
            command.Parameters.AddWithValue("$a", account);
            command.Parameters.AddWithValue("$c", character);
            command.Parameters.AddWithValue("$w", Serialize(weights));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SavePresetAsync(string name, OptimizerWeights weights, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("A preset name is required.", nameof(name));
        ArgumentNullException.ThrowIfNull(weights);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO optimizer_presets(name, weights) VALUES ($n, $w)
                ON CONFLICT(name) DO UPDATE SET weights = excluded.weights;
                """;
            command.Parameters.AddWithValue("$n", name);
            command.Parameters.AddWithValue("$w", Serialize(weights));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<OptimizerPreset>> ListPresetsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "SELECT name, weights FROM optimizer_presets ORDER BY name";
            var presets = new List<OptimizerPreset>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                presets.Add(new OptimizerPreset(reader.GetString(0), Deserialize(reader.GetString(1))));
            return presets;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Serialize(OptimizerWeights weights) => JsonSerializer.Serialize(weights, Json);

    private static OptimizerWeights Deserialize(string json) =>
        JsonSerializer.Deserialize<OptimizerWeights>(json, Json) ?? new OptimizerWeights();

    public ValueTask DisposeAsync()
    {
        _connection.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
