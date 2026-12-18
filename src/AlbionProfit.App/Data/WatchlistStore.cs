using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Data;

/// <summary>Persisted watchlist ids; folded into the hot set on every refresh.</summary>
public sealed class WatchlistStore : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WatchlistStore(string databasePath)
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
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }

        using var create = _connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS watchlist (
                item_id   TEXT PRIMARY KEY,
                added_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS watch_rules (
                character TEXT NOT NULL,
                item_id TEXT NOT NULL,
                quality INTEGER NOT NULL DEFAULT 1,
                city TEXT NOT NULL DEFAULT '',
                max_buy INTEGER NOT NULL DEFAULT 0,
                min_margin REAL NOT NULL DEFAULT 0,
                PRIMARY KEY (character, item_id, quality, city)
            );
            """;
        create.ExecuteNonQuery();
    }

    public async Task AddAsync(string itemId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO watchlist(item_id, added_utc) VALUES ($item, $added)
                ON CONFLICT(item_id) DO NOTHING;
                """;
            command.Parameters.AddWithValue("$item", itemId);
            command.Parameters.AddWithValue("$added",
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RemoveAsync(string itemId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM watchlist WHERE item_id = $item";
            command.Parameters.AddWithValue("$item", itemId);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "SELECT item_id FROM watchlist ORDER BY added_utc DESC";
            var ids = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) ids.Add(reader.GetString(0));
            return ids;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AddRuleAsync(WatchRule rule, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _connection.BeginTransaction();
            await using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO watch_rules(character, item_id, quality, city, max_buy, min_margin)
                VALUES ($character, $item, $quality, $city, $max, $margin)
                ON CONFLICT(character, item_id, quality, city) DO UPDATE SET
                    max_buy = excluded.max_buy, min_margin = excluded.min_margin;
                """;
            AddRuleParameters(command, rule);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await using var legacy = _connection.CreateCommand();
            legacy.Transaction = transaction;
            legacy.CommandText = """
                INSERT INTO watchlist(item_id, added_utc) VALUES ($item, $added)
                ON CONFLICT(item_id) DO NOTHING;
                """;
            legacy.Parameters.AddWithValue("$item", rule.ItemId);
            legacy.Parameters.AddWithValue("$added",
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await legacy.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            transaction.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<WatchRule>> ListRulesAsync(string character, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT character, item_id, quality, city, max_buy, min_margin FROM watch_rules
                WHERE character = $character ORDER BY item_id, city;
                """;
            command.Parameters.AddWithValue("$character", character);
            var rules = new List<WatchRule>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rules.Add(new WatchRule(reader.GetString(0), reader.GetString(1), reader.GetInt32(2),
                    reader.GetString(3), reader.GetInt64(4), reader.GetDouble(5)));
            return rules;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RemoveRuleAsync(string character, string itemId, int quality, string city,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = """
                DELETE FROM watch_rules
                WHERE character = $character AND item_id = $item AND quality = $quality AND city = $city;
                """;
            command.Parameters.AddWithValue("$character", character);
            command.Parameters.AddWithValue("$item", itemId);
            command.Parameters.AddWithValue("$quality", quality);
            command.Parameters.AddWithValue("$city", city);
            var removed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            if (removed)
            {
                // The legacy watchlist row exists only while at least one rule uses the item.
                await using var check = _connection.CreateCommand();
                check.Transaction = command.Transaction;
                check.CommandText = "SELECT 1 FROM watch_rules WHERE item_id = $item LIMIT 1;";
                check.Parameters.AddWithValue("$item", itemId);
                if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                {
                    await using var legacy = _connection.CreateCommand();
                    legacy.Transaction = command.Transaction;
                    legacy.CommandText = "DELETE FROM watchlist WHERE item_id = $item;";
                    legacy.Parameters.AddWithValue("$item", itemId);
                    await legacy.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void AddRuleParameters(SqliteCommand command, WatchRule rule)
    {
        command.Parameters.AddWithValue("$character", rule.Character);
        command.Parameters.AddWithValue("$item", rule.ItemId);
        command.Parameters.AddWithValue("$quality", rule.Quality);
        command.Parameters.AddWithValue("$city", rule.City ?? "");
        command.Parameters.AddWithValue("$max", rule.MaxBuyPrice);
        command.Parameters.AddWithValue("$margin", rule.MinMarginPercent);
    }

    public ValueTask DisposeAsync()
    {
        _connection.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
