using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Data;

public sealed record CachedResponse(string Payload, DateTimeOffset FetchedAtUtc, DateTimeOffset ExpiresAtUtc);

/// <summary>Cached HTTP payloads keyed by the exact request URL, with per-key freshness timestamps.</summary>
public interface IMarketCache
{
    Task<CachedResponse?> GetAsync(string key, CancellationToken cancellationToken = default);

    Task PutAsync(string key, string payload, DateTimeOffset fetchedAtUtc, TimeSpan ttl,
        CancellationToken cancellationToken = default);

    Task<DateTimeOffset?> GetFreshnessAsync(string key, CancellationToken cancellationToken = default);

    Task<bool> InvalidateAsync(string key, CancellationToken cancellationToken = default);
}

public sealed class MarketStore : IMarketCache, IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MarketStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("A database path is required.", nameof(databasePath));

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();

        if (!string.Equals(databasePath, ":memory:", StringComparison.Ordinal))
        {
            using var pragma = _connection.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }

        using var create = _connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS market_cache (
                key         TEXT PRIMARY KEY NOT NULL,
                payload     TEXT NOT NULL,
                fetched_utc TEXT NOT NULL,
                expires_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_market_cache_expiry ON market_cache(expires_utc);
            """;
        create.ExecuteNonQuery();
    }

    public async Task<CachedResponse?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "SELECT payload, fetched_utc, expires_utc FROM market_cache WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            return new CachedResponse(
                reader.GetString(0),
                DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task PutAsync(string key, string payload, DateTimeOffset fetchedAtUtc, TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO market_cache(key, payload, fetched_utc, expires_utc)
                VALUES ($key, $payload, $fetched, $expires)
                ON CONFLICT(key) DO UPDATE SET
                    payload = excluded.payload,
                    fetched_utc = excluded.fetched_utc,
                    expires_utc = excluded.expires_utc;
                """;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$payload", payload);
            command.Parameters.AddWithValue("$fetched", Format(fetchedAtUtc));
            command.Parameters.AddWithValue("$expires", Format(fetchedAtUtc + ttl));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DateTimeOffset?> GetFreshnessAsync(string key, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "SELECT fetched_utc FROM market_cache WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is null
                ? null
                : DateTimeOffset.Parse((string)value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> InvalidateAsync(string key, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM market_cache WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Format(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public ValueTask DisposeAsync()
    {
        _connection.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
