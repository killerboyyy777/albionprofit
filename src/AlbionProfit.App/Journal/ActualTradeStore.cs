using AlbionProfit.App.Calc;

namespace AlbionProfit.App.Journal;

public sealed record ActualTrade(
    long Id,
    DateTimeOffset Timestamp,
    string Character,
    string ItemId,
    string Side,
    long Quantity,
    long UnitPrice,
    string City,
    MarketChannel Channel,
    string Source);

/// <summary>Real buys and sells (captured or manually entered) used as an actual cost basis.</summary>
public sealed class ActualTradeStore : IAsyncDisposable
{
    private readonly SqliteDatabase _db;

    public ActualTradeStore(string? path = null)
    {
        _db = new SqliteDatabase(path ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "AlbionProfit", "store", "actual.db"),
            SqlitePragmaMode.WalNormal);
        using var create = _db.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS actual_trades (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_ms INTEGER NOT NULL,
                character TEXT NOT NULL,
                item_id TEXT NOT NULL,
                side TEXT NOT NULL,
                quantity INTEGER NOT NULL,
                unit_price INTEGER NOT NULL,
                city TEXT NOT NULL DEFAULT '',
                channel INTEGER NOT NULL DEFAULT 0,
                source TEXT NOT NULL DEFAULT 'manual'
            );
            CREATE INDEX IF NOT EXISTS ix_actual_item ON actual_trades(character, item_id, side);
            """;
        create.ExecuteNonQuery();
    }

    public async Task AddAsync(ActualTrade trade, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                INSERT INTO actual_trades(ts_ms, character, item_id, side, quantity, unit_price, city, channel, source)
                VALUES ($ts, $character, $item, $side, $quantity, $price, $city, $channel, $source);
                """;
            command.Parameters.AddWithValue("$ts", trade.Timestamp.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$character", trade.Character);
            command.Parameters.AddWithValue("$item", trade.ItemId);
            command.Parameters.AddWithValue("$side", trade.Side);
            command.Parameters.AddWithValue("$quantity", trade.Quantity);
            command.Parameters.AddWithValue("$price", trade.UnitPrice);
            command.Parameters.AddWithValue("$city", trade.City);
            command.Parameters.AddWithValue("$channel", (int)trade.Channel);
            command.Parameters.AddWithValue("$source", trade.Source);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _db.Gate.Release(); }
    }

    public async Task<IReadOnlyList<ActualTrade>> ListAsync(string character, string itemId,
        CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                SELECT id, ts_ms, character, item_id, side, quantity, unit_price, city, channel, source
                FROM actual_trades WHERE character = $character AND item_id = $item ORDER BY ts_ms DESC;
                """;
            command.Parameters.AddWithValue("$character", character);
            command.Parameters.AddWithValue("$item", itemId);
            var result = new List<ActualTrade>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                result.Add(new ActualTrade(reader.GetInt64(0),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                    reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetInt64(5), reader.GetInt64(6), reader.GetString(7),
                    (MarketChannel)reader.GetInt64(8), reader.GetString(9)));
            return result;
        }
        finally { _db.Gate.Release(); }
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();
}
