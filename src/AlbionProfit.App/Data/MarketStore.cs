using System.Collections.Concurrent;
using System.Globalization;
using AlbionProfit.App.Calc;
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

public sealed class MarketStore : IMarketCache, IMarketQuoteStore, IAsyncDisposable
{
    private readonly SqliteDatabase _db;
    private readonly ITimeSource _time;
    private DateTimeOffset _lastPruneUtc;
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, MarketNormal>> _normalCache =
        new(StringComparer.Ordinal);

    public MarketStore(string databasePath, ITimeSource? time = null)
    {
        _time = time ?? new SystemTimeSource();
        // Start at "just pruned" so the first write of a session never discards rows
        // that were valid when written. Use the injected clock so fake-time tests and
        // production agree on when that window starts.
        _lastPruneUtc = _time.UtcNow;
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("A database path is required.", nameof(databasePath));

        _db = new SqliteDatabase(databasePath, SqlitePragmaMode.WalNormal);

        using var create = _db.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS market_cache (
                key         TEXT PRIMARY KEY NOT NULL,
                payload     TEXT NOT NULL,
                fetched_utc TEXT NOT NULL,
                expires_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_market_cache_expiry ON market_cache(expires_utc);

            CREATE TABLE IF NOT EXISTS market_quotes (
                server        TEXT NOT NULL,
                item_id       TEXT NOT NULL,
                location      TEXT NOT NULL,
                quality       INTEGER NOT NULL,
                sell_min      INTEGER NOT NULL DEFAULT 0,
                sell_at       TEXT,
                buy_max       INTEGER NOT NULL DEFAULT 0,
                buy_at        TEXT,
                observed_utc  TEXT NOT NULL,
                source        TEXT NOT NULL,
                fresh_until_ms INTEGER NOT NULL,
                character_name TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (server, item_id, location, quality)
            );
            CREATE INDEX IF NOT EXISTS ix_market_quotes_fresh ON market_quotes(server, fresh_until_ms);
            -- The hourly prune filters on fresh_until_ms alone; the composite
            -- (server, fresh_until_ms) index cannot serve that predicate (SCAN).
            CREATE INDEX IF NOT EXISTS ix_market_quotes_fresh_ms ON market_quotes(fresh_until_ms);

            CREATE TABLE IF NOT EXISTS market_freshness (
                server         TEXT NOT NULL,
                item_id        TEXT NOT NULL,
                location       TEXT NOT NULL,
                quality        INTEGER NOT NULL,
                fresh_until_ms INTEGER NOT NULL,
                source         TEXT NOT NULL,
                PRIMARY KEY (server, item_id, location, quality)
            );
            CREATE INDEX IF NOT EXISTS ix_market_freshness_expiry ON market_freshness(server, fresh_until_ms);
            -- Same standalone fresh_until_ms prune predicate as market_quotes.
            CREATE INDEX IF NOT EXISTS ix_market_freshness_fresh_ms ON market_freshness(fresh_until_ms);

            CREATE TABLE IF NOT EXISTS market_normals (
                server TEXT NOT NULL DEFAULT 'europe',
                item_id TEXT NOT NULL,
                quality INTEGER NOT NULL,
                normal INTEGER NOT NULL,
                volume_7d REAL NOT NULL DEFAULT 0,
                computed_utc TEXT NOT NULL,
                PRIMARY KEY (server, item_id, quality)
            );

            CREATE TABLE IF NOT EXISTS market_refresh_state (
                server  TEXT NOT NULL,
                kind    TEXT NOT NULL,
                at_utc  TEXT NOT NULL,
                PRIMARY KEY (server, kind)
            );
            """;
        create.ExecuteNonQuery();

        if (!_db.HasColumn("market_quotes", "character_name"))
        {
            using var add = _db.CreateCommand();
            add.CommandText = "ALTER TABLE market_quotes ADD COLUMN character_name TEXT NOT NULL DEFAULT ''";
            add.ExecuteNonQuery();
        }

        // A table can be half-migrated: `server` was added, but a later, partial upgrade left
        // `volume_7d`/`computed_utc` missing. GetNormalsAsync selects all six columns, so such a
        // table would throw "no such column". Rebuild whenever ANY of the three columns added
        // by the server-scoped schema is absent, OR when volume_7d/computed_utc hold NULLs (the
        // read path calls GetDouble/GetString and would throw), OR when server holds NULL/'' (such
        // rows are invisible to every GetNormalsAsync(server)). The rebuild substitutes safe
        // defaults and is a no-op once the full, clean shape is present.
        if (!_db.HasColumn("market_normals", "server")
            || !_db.HasColumn("market_normals", "volume_7d")
            || !_db.HasColumn("market_normals", "computed_utc")
            || NormalsHaveNullMetadata()
            || NormalsHaveEmptyServer())
            MigrateNormalsToServerScopedSchema();
    }

    /// <summary>
    /// Probes for NULL volume_7d/computed_utc values that the canonical NOT NULL schema forbids
    /// but a partial upgrade can leave behind. The caller only reaches this once all three columns
    /// exist (the existence gate short-circuits first); the guard here keeps the probe safe on its
    /// own so a missing column/table never turns this into "no such column".
    /// </summary>
    private bool NormalsHaveNullMetadata()
    {
        if (!_db.HasColumn("market_normals", "volume_7d")
            || !_db.HasColumn("market_normals", "computed_utc"))
            return false;

        using var command = _db.CreateCommand();
        command.CommandText =
            "SELECT EXISTS(SELECT 1 FROM market_normals WHERE volume_7d IS NULL OR computed_utc IS NULL)";
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    /// <summary>
    /// Probes for NULL or empty server values that a partial upgrade can leave behind. Such rows
    /// are invisible to GetNormalsAsync(server), so the rebuild must normalize them.
    /// </summary>
    private bool NormalsHaveEmptyServer()
    {
        if (!_db.HasColumn("market_normals", "server")) return false;

        using var command = _db.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM market_normals WHERE server IS NULL OR server = '')";
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    /// <summary>
    /// Rebuilds the pre-server market_normals table into the server-scoped schema. Existing rows are
    /// read first and reinserted with their own server value (COALESCE(NULLIF(server,''),'europe')
    /// when a server column is present, otherwise 'europe'), so another server's rows are not
    /// collapsed into Europe and cleaned prices don't regress until the next normals refresh. DROP + CREATE +
    /// INSERT run in one transaction: any failure rolls back and the legacy table (with its rows)
    /// stays intact, so a migration error can never leave an empty table. Legacy shapes may lack
    /// volume_7d/computed_utc entirely (or hold NULLs); those get safe defaults.
    /// </summary>
    private void MigrateNormalsToServerScopedSchema()
    {
        var hasServer = _db.HasColumn("market_normals", "server");
        var hasVolume = _db.HasColumn("market_normals", "volume_7d");
        var hasComputed = _db.HasColumn("market_normals", "computed_utc");
        // NULLIF/COALESCE maps both NULL and an empty server to Europe. Carrying any other
        // server through preserves rows that already belong to a non-Europe server.
        var serverExpression = hasServer ? "COALESCE(NULLIF(server, ''), 'europe')" : "'europe'";
        var volumeExpression = hasVolume ? "COALESCE(volume_7d, 0.0)" : "0.0";
        var computedExpression = hasComputed ? "COALESCE(computed_utc, $epoch)" : "$epoch";

        var legacyRows = new List<(string Server, string ItemId, int Quality, long Normal, double Volume, string ComputedUtc)>();
        using (var read = _db.CreateCommand())
        {
            read.CommandText =
                $"SELECT {serverExpression} AS server, item_id, quality, normal, " +
                $"{volumeExpression} AS volume_7d, " +
                $"{computedExpression} AS computed_utc FROM market_normals";
            read.Parameters.AddWithValue("$epoch", Format(DateTimeOffset.UnixEpoch));
            using var reader = read.ExecuteReader();
            while (reader.Read())
                legacyRows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3),
                    reader.GetDouble(4), reader.GetString(5)));
        }

        using var transaction = _db.Connection.BeginTransaction();
        try
        {
            using (var rebuild = _db.CreateCommand())
            {
                rebuild.Transaction = transaction;
                rebuild.CommandText = """
                    DROP TABLE market_normals;
                    CREATE TABLE market_normals (
                        server TEXT NOT NULL DEFAULT 'europe',
                        item_id TEXT NOT NULL,
                        quality INTEGER NOT NULL,
                        normal INTEGER NOT NULL,
                        volume_7d REAL NOT NULL DEFAULT 0,
                        computed_utc TEXT NOT NULL,
                        PRIMARY KEY (server, item_id, quality)
                    );
                    """;
                rebuild.ExecuteNonQuery();
            }

            using (var insert = _db.CreateCommand())
            {
                insert.Transaction = transaction;
                // Rows keep their carried server ('europe' for legacy tables with no server).
                // OR REPLACE keeps duplicate (server, item_id, quality) keys from aborting the
                // migration; last one wins, matching the upsert semantics used by SetNormalsAsync.
                insert.CommandText = """
                    INSERT OR REPLACE INTO market_normals(server, item_id, quality, normal, volume_7d, computed_utc)
                    VALUES ($server, $item, $quality, $normal, $volume, $at);
                    """;
                foreach (var row in legacyRows)
                {
                    insert.Parameters.Clear();
                    insert.Parameters.AddWithValue("$server", row.Server);
                    insert.Parameters.AddWithValue("$item", row.ItemId);
                    insert.Parameters.AddWithValue("$quality", row.Quality);
                    insert.Parameters.AddWithValue("$normal", row.Normal);
                    insert.Parameters.AddWithValue("$volume", row.Volume);
                    insert.Parameters.AddWithValue("$at", row.ComputedUtc);
                    insert.ExecuteNonQuery();
                }
            }
            transaction.Commit();
        }
        catch
        {
            try { transaction.Rollback(); }
            catch { /* a failed commit may have ended the transaction; keep the original error */ }
            throw;
        }
    }


    public async Task<CachedResponse?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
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
            _db.Gate.Release();
        }
    }

    public async Task PutAsync(string key, string payload, DateTimeOffset fetchedAtUtc, TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                INSERT INTO market_cache(key, payload, fetched_utc, expires_utc)
                VALUES ($key, $payload, $fetched, $expires)
                ON CONFLICT(key) DO UPDATE SET
                    payload = excluded.payload,
                    fetched_utc = excluded.fetched_utc,
                    expires_utc = excluded.expires_utc
                WHERE excluded.fetched_utc >= market_cache.fetched_utc;
                """;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$payload", payload);
            // Format() emits fixed-width UTC ISO-8601 ("O"), so the WHERE guard above
            // compares fetched times lexicographically = chronologically: a write with
            // an older fetched time cannot overwrite a newer row's payload or timestamp.
            // >= keeps last-write-wins on an equal (same-instant) fetch time while still
            // blocking strictly older writes.
            command.Parameters.AddWithValue("$fetched", Format(fetchedAtUtc));
            // Expiry choice (finding 8): keep the newest row's expires_utc. The WHERE
            // guard applies to the WHOLE update, not per column, so a rejected older
            // write cannot change payload, fetched_utc, or expires_utc at all. An
            // accepted write's expiry is derived from excluded.fetched_utc, which by
            // the guard is the newest fetch time, hence it equals market_cache.fetched_utc
            // + ttl once stored. A rejected older fetchedAt never reaches the stored
            // expiry, so AodpClient cannot serve a stale payload as fresh.
            command.Parameters.AddWithValue("$expires", Format(fetchedAtUtc + ttl));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            // Cache-only sessions never reach UpsertQuotesAsync, so expire market_cache
            // rows here too. Same hourly gate as the quote writers, under the same gate.
            await PruneIfDueAsync(_time.UtcNow.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<DateTimeOffset?> GetFreshnessAsync(string key, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "SELECT fetched_utc FROM market_cache WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is null
                ? null
                : DateTimeOffset.Parse((string)value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<bool> InvalidateAsync(string key, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "DELETE FROM market_cache WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task UpsertRestQuotesAsync(IEnumerable<MarketQuote> quotes, long nowMs,
        CancellationToken cancellationToken = default)
    {
        var values = quotes.ToList();
        if (values.Count == 0) return;
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            // One read for the batch instead of one SELECT per quote.
            var liveFresh = await LoadLiveFreshKeysAsync(transaction, values[0].Server, nowMs, cancellationToken)
                .ConfigureAwait(false);
            await using var quoteCommand = CreateQuoteCommand(transaction);
            await using var freshCommand = CreateFreshCommand(transaction);
            foreach (var quote in values)
            {
                if (liveFresh.Contains(quote.Key)) continue; // live observation wins over REST
                await UpsertCoreAsync(quoteCommand, freshCommand, quote, cancellationToken).ConfigureAwait(false);
            }
            transaction.Commit();
            await PruneIfDueAsync(nowMs, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task UpsertQuotesAsync(IEnumerable<MarketQuote> quotes, CancellationToken cancellationToken = default)
    {
        var values = quotes.ToList();
        if (values.Count == 0) return;

        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            await using var quoteCommand = CreateQuoteCommand(transaction);
            await using var freshCommand = CreateFreshCommand(transaction);
            foreach (var quote in values)
                await UpsertCoreAsync(quoteCommand, freshCommand, quote, cancellationToken).ConfigureAwait(false);
            transaction.Commit();
            await PruneIfDueAsync(_time.UtcNow.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private static void AddKeyParameters(SqliteCommand command, MarketQuote quote)
    {
        command.Parameters.AddWithValue("$server", quote.Server);
        command.Parameters.AddWithValue("$item", quote.ItemId);
        command.Parameters.AddWithValue("$location", quote.Location);
        command.Parameters.AddWithValue("$quality", quote.Quality);
    }

    private async Task<HashSet<string>> LoadLiveFreshKeysAsync(SqliteTransaction transaction, string server,
        long nowMs, CancellationToken cancellationToken)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await using var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT item_id, location, quality FROM market_freshness
            WHERE server = $server AND source = 'Live' AND fresh_until_ms > $now;
            """;
        command.Parameters.AddWithValue("$server", server);
        command.Parameters.AddWithValue("$now", nowMs);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            keys.Add(MarketQuote.KeyFor(reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        return keys;
    }

    private SqliteCommand CreateQuoteCommand(SqliteTransaction transaction)
    {
        var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO market_quotes
                (server, item_id, location, quality, sell_min, sell_at, buy_max, buy_at,
                 observed_utc, source, fresh_until_ms, character_name)
            VALUES
                ($server, $item, $location, $quality, $sell, $sellAt, $buy, $buyAt,
                 $observed, $source, $fresh, $character)
            ON CONFLICT(server, item_id, location, quality) DO UPDATE SET
                sell_min = excluded.sell_min, sell_at = excluded.sell_at,
                buy_max = excluded.buy_max, buy_at = excluded.buy_at,
                observed_utc = excluded.observed_utc, source = excluded.source,
                fresh_until_ms = excluded.fresh_until_ms,
                character_name = excluded.character_name;
            """;
        return command;
    }

    private SqliteCommand CreateFreshCommand(SqliteTransaction transaction)
    {
        var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO market_freshness(server, item_id, location, quality, fresh_until_ms, source)
            VALUES ($server, $item, $location, $quality, $fresh, $source)
            ON CONFLICT(server, item_id, location, quality) DO UPDATE SET
                fresh_until_ms = excluded.fresh_until_ms, source = excluded.source;
            """;
        return command;
    }

    private static async Task UpsertCoreAsync(SqliteCommand command, SqliteCommand freshCommand,
        MarketQuote quote, CancellationToken cancellationToken)
    {
        var source = quote.Source.ToString();
        command.Parameters.Clear();
        AddKeyParameters(command, quote);
        command.Parameters.AddWithValue("$sell", quote.SellPriceMin);
        command.Parameters.AddWithValue("$sellAt", Optional(quote.SellPriceMinAt));
        command.Parameters.AddWithValue("$buy", quote.BuyPriceMax);
        command.Parameters.AddWithValue("$buyAt", Optional(quote.BuyPriceMaxAt));
        command.Parameters.AddWithValue("$observed", Format(quote.ObservedUtc));
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$fresh", quote.FreshUntilMs);
        command.Parameters.AddWithValue("$character", quote.CharacterName ?? "");
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        freshCommand.Parameters.Clear();
        AddKeyParameters(freshCommand, quote);
        freshCommand.Parameters.AddWithValue("$fresh", quote.FreshUntilMs);
        freshCommand.Parameters.AddWithValue("$source", source);
        await freshCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Housekeeping runs at most once an hour, not inside every write transaction.</summary>
    private async Task PruneIfDueAsync(long nowMs, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(nowMs);
        if (now - _lastPruneUtc < TimeSpan.FromHours(1)) return;
        _lastPruneUtc = now;

        var cutoff = nowMs - TimeSpan.FromHours(24).Ticks / TimeSpan.TicksPerMillisecond;
        await using var command = _db.CreateCommand();
        command.CommandText = """
            DELETE FROM market_quotes WHERE fresh_until_ms < $cutoff;
            DELETE FROM market_freshness WHERE fresh_until_ms < $cutoff;
            DELETE FROM market_cache WHERE expires_utc < $cutoffIso;
            """;
        command.Parameters.AddWithValue("$cutoff", cutoff);
        command.Parameters.AddWithValue("$cutoffIso", Format(DateTimeOffset.FromUnixTimeMilliseconds(cutoff)));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads cleaned quotes without ever blocking the caller's (UI) thread. Microsoft.Data.Sqlite's
    /// *Async APIs complete synchronously, so a 20k-row scan and clean used to finish on the UI thread
    /// (~0.31-0.37 s). The whole read - gate acquisition, query, clean and materialisation - now runs
    /// on a thread-pool worker. Signature, gate semantics and returned quotes are unchanged.
    /// </summary>
    public Task<IReadOnlyList<MarketQuote>> GetQuotesAsync(
        string server,
        IReadOnlyList<string> itemIds,
        IReadOnlyList<string> locations,
        IReadOnlyList<int> qualities,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => GetQuotesCoreAsync(server, itemIds, locations, qualities, cancellationToken),
            cancellationToken);

    /// <summary>Offloaded read body; identical to the previous synchronous-on-caller implementation.</summary>
    private async Task<IReadOnlyList<MarketQuote>> GetQuotesCoreAsync(
        string server,
        IReadOnlyList<string> itemIds,
        IReadOnlyList<string> locations,
        IReadOnlyList<int> qualities,
        CancellationToken cancellationToken)
    {
        var wantedItems = itemIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        var wantedLocations = locations.Where(city => !string.IsNullOrWhiteSpace(city)).Distinct(StringComparer.Ordinal).ToArray();
        var wantedQualities = qualities.Distinct().ToArray();
        if (wantedItems.Length == 0 || wantedLocations.Length == 0 || wantedQualities.Length == 0)
            return [];

        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            var itemParameters = string.Join(",", wantedItems.Select((_, index) => $"$item{index}"));
            var locationParameters = string.Join(",", wantedLocations.Select((_, index) => $"$loc{index}"));
            var qualityParameters = string.Join(",", wantedQualities.Select((_, index) => $"$q{index}"));
            command.CommandText = $"""
                SELECT item_id, location, quality, sell_min, sell_at, buy_max, buy_at,
                       observed_utc, source, fresh_until_ms, character_name
                FROM market_quotes
                WHERE server = $server
                  AND item_id IN ({itemParameters})
                  AND location IN ({locationParameters})
                  AND quality IN ({qualityParameters});
                """;
            command.Parameters.AddWithValue("$server", server);
            for (var index = 0; index < wantedItems.Length; index++)
                command.Parameters.AddWithValue($"$item{index}", wantedItems[index]);
            for (var index = 0; index < wantedLocations.Length; index++)
                command.Parameters.AddWithValue($"$loc{index}", wantedLocations[index]);
            for (var index = 0; index < wantedQualities.Length; index++)
                command.Parameters.AddWithValue($"$q{index}", wantedQualities[index]);

            // Reuse the in-memory, invalidated-on-write normals cache instead of
            // re-reading the whole table for every quote query.
            var normals = await GetNormalsCoreAsync(server, cancellationToken).ConfigureAwait(false);

            var cleaner = new PriceCleaner();
            var now = _time.UtcNow;
            var quotes = new List<MarketQuote>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var item = reader.GetString(0);
                var location = reader.GetString(1);
                var quality = reader.GetInt32(2);

                var normal = normals.GetValueOrDefault(MarketQuote.KeyFor(item, "", quality))?.Normal ?? 0;
                var artifact = item.Contains("ARTEFACT", StringComparison.Ordinal)
                               || item.Contains("AVALON", StringComparison.Ordinal);
                var sellAt = ParseOptional(reader, 4);
                var sell = cleaner.CleanAsk(reader.GetInt64(3), normal, sellAt, now,
                    PriceKind.CityAsk, artifact).Value;
                var rawBuy = reader.GetInt64(5);
                var buyAt = ParseOptional(reader, 6);
                // Black Market bids are legitimately above city normals. Reading them
                // through the 1.4× CityAsk cap truncated them to 1.4× at read time and
                // made the scanner's wider BM cap inert; clean them with the BM rule.
                // Ordinary city bids use the bid-specific rule: the below-floor zeroing
                // is an ask-only rule and must not erase a legitimate low bid.
                var buy = rawBuy > 0
                    ? IsBlackMarket(location)
                        ? cleaner.BlackMarket(rawBuy, null, null, normal).Value
                        : cleaner.CleanBid(rawBuy, normal, buyAt, now, artifact).Value
                    : 0;

                quotes.Add(new MarketQuote(
                    server, item, location, quality,
                    sell, sellAt,
                    buy, buyAt,
                    DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    Enum.Parse<QuoteSource>(reader.GetString(8)),
                    reader.GetInt64(9),
                    reader.GetString(10)));
            }
            return quotes;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private static bool IsBlackMarket(string location) =>
        string.Equals(location, CraftingCalculator.BlackMarketCity, StringComparison.OrdinalIgnoreCase);

    public async Task<HashSet<string>> GetFreshKeysAsync(
        string server, long nowMs, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                SELECT item_id, location, quality FROM market_freshness
                WHERE server = $server AND source = 'Live' AND fresh_until_ms > $now;
                """;
            command.Parameters.AddWithValue("$server", server);
            command.Parameters.AddWithValue("$now", nowMs);

            var keys = new HashSet<string>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                keys.Add(MarketQuote.KeyFor(reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
            return keys;
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<IReadOnlyDictionary<string, MarketNormal>> GetNormalsAsync(
        string server, CancellationToken cancellationToken = default)
    {
        if (_normalCache.TryGetValue(server, out var cached)) return cached;
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await GetNormalsCoreAsync(server, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    /// <summary>Caller must hold _db.Gate; used by both the public getter and quote reads.</summary>
    private async Task<IReadOnlyDictionary<string, MarketNormal>> GetNormalsCoreAsync(
        string server, CancellationToken cancellationToken)
    {
        if (_normalCache.TryGetValue(server, out var cached)) return cached;
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "SELECT server, item_id, quality, normal, volume_7d, computed_utc FROM market_normals WHERE server = $server";
            command.Parameters.AddWithValue("$server", server);
            var result = new Dictionary<string, MarketNormal>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var normal = new MarketNormal(
                    reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3),
                    reader.GetDouble(4), Parse(reader.GetString(5)));
                result[MarketQuote.KeyFor(normal.ItemId, "", normal.Quality)] = normal;
            }
            _normalCache[server] = result;
            return result;
        }
    }

    public async Task SetNormalsAsync(
        string server, IEnumerable<MarketNormal> normals, CancellationToken cancellationToken = default)
    {
        var values = normals.ToArray();
        if (values.Length == 0) return;
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            await using var command = _db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO market_normals(server, item_id, quality, normal, volume_7d, computed_utc)
                VALUES ($server, $item, $quality, $normal, $volume, $at)
                ON CONFLICT(server, item_id, quality) DO UPDATE SET
                    normal = excluded.normal, volume_7d = excluded.volume_7d,
                    computed_utc = excluded.computed_utc;
                """;
            foreach (var normal in values)
            {
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$server", normal.Server);
                command.Parameters.AddWithValue("$item", normal.ItemId);
                command.Parameters.AddWithValue("$quality", normal.Quality);
                command.Parameters.AddWithValue("$normal", normal.Normal);
                command.Parameters.AddWithValue("$volume", normal.Volume7d);
                command.Parameters.AddWithValue("$at", Format(normal.ComputedUtc));
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            transaction.Commit();
            foreach (var affected in values.Select(value => value.Server).Distinct(StringComparer.Ordinal))
                _normalCache.TryRemove(affected, out _);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task<DateTimeOffset?> GetLastRefreshAsync(
        string server, string kind, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = "SELECT at_utc FROM market_refresh_state WHERE server = $server AND kind = $kind";
            command.Parameters.AddWithValue("$server", server);
            command.Parameters.AddWithValue("$kind", kind);
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is null ? null : Parse((string)value);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task SetLastRefreshAsync(
        string server, string kind, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                INSERT INTO market_refresh_state(server, kind, at_utc) VALUES ($server, $kind, $at)
                ON CONFLICT(server, kind) DO UPDATE SET at_utc = excluded.at_utc;
                """;
            command.Parameters.AddWithValue("$server", server);
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$at", Format(at));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private static object Optional(DateTimeOffset? value) =>
        value.HasValue ? Format(value.Value) : DBNull.Value;

    private static DateTimeOffset? ParseOptional(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? null
            : DateTimeOffset.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string Format(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public ValueTask DisposeAsync() => _db.DisposeAsync();
}
