using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Services;

/// <summary>Per-account scanner thresholds and module toggles.</summary>
public sealed class AlertSettings
{
    public int ScanIntervalSeconds { get; set; } = 60;

    public double MinProfit { get; set; } = 1000;

    public double MinRoi { get; set; } = 5;

    public bool Flipper { get; set; } = true;

    public bool BlackMarket { get; set; } = true;

    public bool Crafting { get; set; }

    public bool Refining { get; set; }

    public bool Island { get; set; }

    public bool Transport { get; set; }

    public bool Optimizer { get; set; } = true;

    public bool Enchanting { get; set; }

    public bool Laborers { get; set; }

    public bool IsEnabled(string module) => module switch
    {
        "Flipper" => Flipper,
        "Black Market" => BlackMarket,
        "Crafting" => Crafting,
        "Refining" => Refining,
        "Island" => Island,
        "Transport" => Transport,
        "Optimizer" => Optimizer,
        "Enchanting" => Enchanting,
        "Laborers" => Laborers,
        _ => false
    };
}

public sealed class AlertSettingsStore : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly SqliteDatabase _db;

    public AlertSettingsStore(string databasePath)
    {
        _db = new SqliteDatabase(databasePath, SqlitePragmaMode.WalNormal);
        using var create = _db.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS alert_settings (
                account TEXT PRIMARY KEY,
                settings TEXT NOT NULL
            );
            """;
        create.ExecuteNonQuery();
    }

    public async Task<AlertSettings> LoadAsync(string account, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "SELECT settings FROM alert_settings WHERE account = $account";
            command.Parameters.AddWithValue("$account", account);
            var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            return json is null ? new AlertSettings()
                : JsonSerializer.Deserialize<AlertSettings>(json, Json) ?? new AlertSettings();
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task SaveAsync(string account, AlertSettings settings, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                INSERT INTO alert_settings(account, settings) VALUES ($account, $settings)
                ON CONFLICT(account) DO UPDATE SET settings = excluded.settings;
                """;
            command.Parameters.AddWithValue("$account", account);
            command.Parameters.AddWithValue("$settings", JsonSerializer.Serialize(settings, Json));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();
}
