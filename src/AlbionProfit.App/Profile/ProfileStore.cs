using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using AlbionProfit.App.Calc;
using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Profile;

/// <summary>
/// Durable account settings plus one row per character, keyed by character name.
/// Exactly one character is active; the capture and the hot set follow that row.
/// </summary>
public sealed class ProfileStore : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly SqliteDatabase _db;

    public ProfileStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("A database path is required.", nameof(databasePath));

        _db = new SqliteDatabase(databasePath, SqlitePragmaMode.WalNormal);

        using var create = _db.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS account_settings (
                id              INTEGER PRIMARY KEY CHECK (id = 1),
                server          TEXT NOT NULL DEFAULT 'europe',
                premium         INTEGER NOT NULL DEFAULT 0,
                default_tax     REAL NOT NULL DEFAULT 0.08
            );
            CREATE TABLE IF NOT EXISTS characters (
                name            TEXT PRIMARY KEY,
                player_id       TEXT NOT NULL DEFAULT '',
                premium         INTEGER NOT NULL DEFAULT 0,
                wallet_silver   INTEGER NOT NULL DEFAULT 0,
                materials       TEXT NOT NULL DEFAULT '{}',
                only_affordable INTEGER NOT NULL DEFAULT 0,
                doability       TEXT NOT NULL DEFAULT '{}',
                focus_pool      INTEGER NOT NULL DEFAULT 30000,
                city            TEXT NOT NULL DEFAULT 'Bridgewatch',
                budget          REAL NOT NULL DEFAULT 1000000,
                carry_weight    REAL NOT NULL DEFAULT 400,
                island_size     INTEGER NOT NULL DEFAULT 1,
                trip_hours      REAL NOT NULL DEFAULT 1,
                risk_weight     REAL NOT NULL DEFAULT 1,
                premium_doubles_earthworms INTEGER NOT NULL DEFAULT 0,
                tier_caps       TEXT NOT NULL DEFAULT '{}',
                enchant_caps    TEXT NOT NULL DEFAULT '{}',
                spec_levels     TEXT NOT NULL DEFAULT '{}',
                laborer_counts  TEXT NOT NULL DEFAULT '{}',
                preferences     TEXT NOT NULL DEFAULT '{}',
                is_active       INTEGER NOT NULL DEFAULT 0,
                updated_utc     TEXT NOT NULL
            );
            INSERT OR IGNORE INTO account_settings(id, server, premium, default_tax)
            VALUES (1, 'europe', 0, 0.08);
            """;
        create.ExecuteNonQuery();

        var columns = new List<string>();
        using (var column = _db.CreateCommand())
        {
            column.CommandText = "PRAGMA table_info(characters)";
            using var reader = column.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        foreach (var (name, definition) in new[]
                 {
                     ("premium", "INTEGER NOT NULL DEFAULT 0"),
                     ("wallet_silver", "INTEGER NOT NULL DEFAULT 0"),
                     ("materials", "TEXT NOT NULL DEFAULT '{}'"),
                     ("only_affordable", "INTEGER NOT NULL DEFAULT 0"),
                     ("doability", "TEXT NOT NULL DEFAULT '{}'"),
                     ("trip_hours", "REAL NOT NULL DEFAULT 1"),
                     ("risk_weight", "REAL NOT NULL DEFAULT 1"),
                     ("premium_doubles_earthworms", "INTEGER NOT NULL DEFAULT 0")
                 })
        {
            if (columns.Contains(name, StringComparer.Ordinal)) continue;
            using var add = _db.CreateCommand();
            add.CommandText = $"ALTER TABLE characters ADD COLUMN {name} {definition}";
            add.ExecuteNonQuery();
        }

        if (!_db.HasColumn("account_settings", "channels"))
        {
            using var add = _db.CreateCommand();
            add.CommandText = "ALTER TABLE account_settings ADD COLUMN channels TEXT NOT NULL DEFAULT '{\"Buy\":0,\"Sell\":0}'";
            add.ExecuteNonQuery();
        }
        foreach (var name in new[] { "calc_channels", "calc_cities" })
        {
            if (_db.HasColumn("characters", name)) continue;
            using var add = _db.CreateCommand();
            add.CommandText = $"ALTER TABLE characters ADD COLUMN {name} TEXT NOT NULL DEFAULT '{{}}'";
            add.ExecuteNonQuery();
        }

        MigrateLegacySingleCharacter();
    }

    public async Task<ProfileState> LoadStateAsync(CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var account = new AccountSettings();
            await using (var accountCommand = _db.CreateCommand())
            {
                accountCommand.CommandText = "SELECT server, premium, default_tax, channels FROM account_settings WHERE id = 1";
                await using var reader = await accountCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    account.Server = reader.GetString(0);
                    account.Premium = reader.GetInt64(1) != 0;
                    account.DefaultTaxRate = reader.GetDouble(2);
                    account.Channels = ReadJson(reader, "channels", MarketChannelPair.Default);
                }
            }

            var characters = new ObservableCollection<CharacterProfile>();
            CharacterProfile? active = null;
            await using (var command = _db.CreateCommand())
            {
                command.CommandText = "SELECT * FROM characters ORDER BY is_active DESC, name";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var character = new CharacterProfile
                    {
                        Name = reader.GetString(reader.GetOrdinal("name")),
                        PlayerId = reader.GetString(reader.GetOrdinal("player_id")),
                        Premium = reader.GetInt64(reader.GetOrdinal("premium")) != 0,
                        WalletSilver = reader.GetInt64(reader.GetOrdinal("wallet_silver")),
                        MaterialsOnHand = ReadLongMap(reader, "materials"),
                        OnlyAffordable = reader.GetInt64(reader.GetOrdinal("only_affordable")) != 0,
                        Filters = ReadJson(reader, "doability", new DoabilityFilters()),
                        FocusPool = (int)reader.GetInt64(reader.GetOrdinal("focus_pool")),
                        City = reader.GetString(reader.GetOrdinal("city")),
                        Budget = reader.GetDouble(reader.GetOrdinal("budget")),
                        CarryWeight = reader.GetDouble(reader.GetOrdinal("carry_weight")),
                        IslandSize = (int)reader.GetInt64(reader.GetOrdinal("island_size")),
                        TripHours = reader.GetDouble(reader.GetOrdinal("trip_hours")),
                        RiskWeight = reader.GetDouble(reader.GetOrdinal("risk_weight")),
                        PremiumDoublesEarthworms = reader.GetInt64(reader.GetOrdinal("premium_doubles_earthworms")) != 0,
                        TierCaps = ReadMap(reader, "tier_caps"),
                        EnchantCaps = ReadMap(reader, "enchant_caps"),
                        SpecLevels = ReadMap(reader, "spec_levels"),
                        LaborerCounts = ReadMap(reader, "laborer_counts"),
                        LearnedPreferences = ReadStringMap(reader, "preferences"),
                        CalculatorChannels = ReadJson(reader, "calc_channels",
                            new Dictionary<string, MarketChannelPair>(StringComparer.Ordinal)),
                        CalculatorCities = ReadJson(reader, "calc_cities",
                            new Dictionary<string, CityPair>(StringComparer.Ordinal))
                    };
                    characters.Add(character);
                    if (reader.GetInt64(reader.GetOrdinal("is_active")) != 0) active = character;
                }
            }

            active ??= characters.FirstOrDefault();
            return new ProfileState(account, characters, active);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task SaveAccountAsync(AccountSettings account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = _db.CreateCommand();
            command.CommandText = """
                INSERT INTO account_settings(id, server, premium, default_tax, channels)
                VALUES (1, $server, $premium, $tax, $channels)
                ON CONFLICT(id) DO UPDATE SET
                    server = excluded.server, premium = excluded.premium, default_tax = excluded.default_tax,
                    channels = excluded.channels;
                """;
            command.Parameters.AddWithValue("$server", account.Server ?? "europe");
            command.Parameters.AddWithValue("$premium", account.Premium ? 1 : 0);
            command.Parameters.AddWithValue("$tax", account.DefaultTaxRate);
            command.Parameters.AddWithValue("$channels", JsonSerializer.Serialize(account.Channels, Json));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task SaveCharacterAsync(CharacterProfile character, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(character);
        if (string.IsNullOrWhiteSpace(character.Name))
            throw new ArgumentException("A character name is required.", nameof(character));

        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            await using var command = _db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO characters
                    (name, player_id, premium, wallet_silver, materials, only_affordable,
                     focus_pool, city, budget, carry_weight, island_size,
                     tier_caps, enchant_caps, spec_levels, laborer_counts, preferences, doability,
                     calc_channels, calc_cities, trip_hours, risk_weight, premium_doubles_earthworms,
                     is_active, updated_utc)
                VALUES
                    ($name, $player, $premium, $wallet, $materials, $affordable,
                     $focus, $city, $budget, $weight, $island,
                     $tiers, $enchants, $specs, $laborers, $preferences, $doability,
                     $calc_channels, $calc_cities, $trip_hours, $risk_weight, $worms,
                     CASE WHEN NOT EXISTS (SELECT 1 FROM characters WHERE is_active = 1) THEN 1 ELSE 0 END,
                     $updated)
                ON CONFLICT(name) DO UPDATE SET
                    player_id = excluded.player_id, premium = excluded.premium,
                    wallet_silver = excluded.wallet_silver, materials = excluded.materials,
                    only_affordable = excluded.only_affordable, doability = excluded.doability,
                    focus_pool = excluded.focus_pool,
                    city = excluded.city, budget = excluded.budget,
                    carry_weight = excluded.carry_weight, island_size = excluded.island_size,
                    tier_caps = excluded.tier_caps, enchant_caps = excluded.enchant_caps,
                    spec_levels = excluded.spec_levels, laborer_counts = excluded.laborer_counts,
                    preferences = excluded.preferences, updated_utc = excluded.updated_utc,
                    calc_channels = excluded.calc_channels, calc_cities = excluded.calc_cities,
                    trip_hours = excluded.trip_hours, risk_weight = excluded.risk_weight,
                    premium_doubles_earthworms = excluded.premium_doubles_earthworms;
                """;
            AddCharacterParameters(command, character);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            transaction.Commit();
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task SetActiveAsync(string name, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            await using var find = _db.CreateCommand();
            find.Transaction = transaction;
            find.CommandText = "SELECT COUNT(*) FROM characters WHERE name = $name";
            find.Parameters.AddWithValue("$name", name);
            if ((long)(await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! == 0)
                throw new InvalidOperationException($"Character '{name}' is not in the profile.");

            await using var clear = _db.CreateCommand();
            clear.Transaction = transaction;
            clear.CommandText = "UPDATE characters SET is_active = 0 WHERE is_active = 1";
            await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var activate = _db.CreateCommand();
            activate.Transaction = transaction;
            activate.CommandText = "UPDATE characters SET is_active = 1 WHERE name = $name";
            activate.Parameters.AddWithValue("$name", name);
            await activate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            transaction.Commit();
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    public async Task DeleteCharacterAsync(string name, CancellationToken cancellationToken = default)
    {
        await _db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var transaction = _db.Connection.BeginTransaction();
            await using var delete = _db.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM characters WHERE name = $name";
            delete.Parameters.AddWithValue("$name", name);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var ensureActive = _db.CreateCommand();
            ensureActive.Transaction = transaction;
            ensureActive.CommandText = """
                UPDATE characters SET is_active = 1
                WHERE NOT EXISTS (SELECT 1 FROM characters WHERE is_active = 1)
                  AND name = (SELECT name FROM characters ORDER BY name LIMIT 1);
                """;
            await ensureActive.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            transaction.Commit();
        }
        finally
        {
            _db.Gate.Release();
        }
    }

    private void AddCharacterParameters(SqliteCommand command, CharacterProfile character)
    {
        command.Parameters.AddWithValue("$name", character.Name);
        command.Parameters.AddWithValue("$player", character.PlayerId ?? "");
        command.Parameters.AddWithValue("$premium", character.Premium ? 1 : 0);
        command.Parameters.AddWithValue("$wallet", character.WalletSilver);
        command.Parameters.AddWithValue("$materials",
            JsonSerializer.Serialize(character.MaterialsOnHand ?? new Dictionary<string, long>(StringComparer.Ordinal), Json));
        command.Parameters.AddWithValue("$affordable", character.OnlyAffordable ? 1 : 0);
        command.Parameters.AddWithValue("$doability",
            JsonSerializer.Serialize(character.Filters ?? new DoabilityFilters(), Json));
        command.Parameters.AddWithValue("$focus", character.FocusPool);
        command.Parameters.AddWithValue("$city", character.City ?? "");
        command.Parameters.AddWithValue("$budget", character.Budget);
        command.Parameters.AddWithValue("$weight", character.CarryWeight);
        command.Parameters.AddWithValue("$island", character.IslandSize);
        command.Parameters.AddWithValue("$tiers", Serialize(character.TierCaps));
        command.Parameters.AddWithValue("$enchants", Serialize(character.EnchantCaps));
        command.Parameters.AddWithValue("$specs", Serialize(character.SpecLevels));
        command.Parameters.AddWithValue("$laborers", Serialize(character.LaborerCounts));
        command.Parameters.AddWithValue("$preferences",
            JsonSerializer.Serialize(character.LearnedPreferences ?? new Dictionary<string, string>(StringComparer.Ordinal), Json));
        command.Parameters.AddWithValue("$calc_channels",
            JsonSerializer.Serialize(character.CalculatorChannels ?? new Dictionary<string, MarketChannelPair>(StringComparer.Ordinal), Json));
        command.Parameters.AddWithValue("$calc_cities",
            JsonSerializer.Serialize(character.CalculatorCities ?? new Dictionary<string, CityPair>(StringComparer.Ordinal), Json));
        command.Parameters.AddWithValue("$trip_hours", character.TripHours);
        command.Parameters.AddWithValue("$risk_weight", character.RiskWeight);
        command.Parameters.AddWithValue("$worms", character.PremiumDoublesEarthworms ? 1 : 0);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// One corrupt JSON column must not discard the whole profile state. Substitute only
    /// that column's default so every other character/account setting survives the open.
    /// </summary>
    private static T ReadJson<T>(SqliteDataReader reader, string column, T fallback)
    {
        try
        {
            var raw = reader.GetString(reader.GetOrdinal(column));
            return string.IsNullOrWhiteSpace(raw) ? fallback
                : JsonSerializer.Deserialize<T>(raw, Json) ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    private static Dictionary<string, int> ReadMap(SqliteDataReader reader, string column) =>
        ReadJson(reader, column, new Dictionary<string, int>(StringComparer.Ordinal));

    private static Dictionary<string, long> ReadLongMap(SqliteDataReader reader, string column) =>
        ReadJson(reader, column, new Dictionary<string, long>(StringComparer.Ordinal));

    private static Dictionary<string, string> ReadStringMap(SqliteDataReader reader, string column) =>
        ReadJson(reader, column, new Dictionary<string, string>(StringComparer.Ordinal));

    private static string Serialize(Dictionary<string, int> map) =>
        JsonSerializer.Serialize(map ?? new Dictionary<string, int>(StringComparer.Ordinal), Json);

    // Defaults for the one-off legacy import. They intentionally mirror the CREATE TABLE
    // defaults above, so a NULL in any legacy column becomes the same value a fresh row gets.
    private const string LegacyNameDefault = "'Unnamed'";
    private const string LegacyTextDefault = "''";
    private const string LegacyIntDefault = "0";
    private const string LegacyFocusDefault = "30000";
    private const string LegacyIslandDefault = "1";
    private const string LegacyBudgetDefault = "1000000.0";
    private const string LegacyCarryWeightDefault = "400.0";
    private const string LegacyJsonDefault = "'{}'";
    private const string LegacyServerDefault = "'europe'";
    private const string LegacyTaxDefault = "0.08";

    /// <summary>
    /// One-off import of the old single-character <c>character_profile</c> shape. The old
    /// code read straight with GetString/GetInt64/GetDouble, so a single NULL threw during
    /// construction and the next startup retried the same broken import forever. Every
    /// value is now COALESCEd to the documented default and read through IsDBNull-safe
    /// helpers. Columns a particular legacy shape never had simply fall back to their
    /// literal default, so the import tolerates old tables with a wider or narrower shape.
    /// INSERT OR IGNORE plus dropping the source table keep it idempotent.
    /// </summary>
    private void MigrateLegacySingleCharacter()
    {
        using var table = _db.CreateCommand();
        table.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'character_profile'";
        if ((long)table.ExecuteScalar()! == 0) return;

        var legacyColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = _db.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(character_profile)";
            using var reader = info.ExecuteReader();
            while (reader.Read()) legacyColumns.Add(reader.GetString(1));
        }

        // A legacy column that exists is read with COALESCE(col, default); one that does
        // not exist is replaced by the literal default so the SELECT never fails either.
        string Coalesce(string source, string fallback) =>
            legacyColumns.Contains(source) ? $"COALESCE(\"{source}\", {fallback})" : fallback;

        string LegacyScalar(string source, string fallback)
        {
            if (!legacyColumns.Contains(source)) return fallback;
            var row = legacyColumns.Contains("id") ? " WHERE id = 1" : " LIMIT 1";
            return $"COALESCE((SELECT \"{source}\" FROM character_profile{row}), {fallback})";
        }

        var rowFilter = legacyColumns.Contains("id") ? " WHERE id = 1" : " LIMIT 1";
        using var read = _db.CreateCommand();
        read.CommandText =
            "SELECT " +
            Coalesce("character_name", LegacyNameDefault) + " AS name, " +
            Coalesce("player_id", LegacyTextDefault) + " AS player_id, " +
            Coalesce("premium", LegacyIntDefault) + " AS premium, " +
            Coalesce("wallet_silver", LegacyIntDefault) + " AS wallet_silver, " +
            Coalesce("materials", LegacyJsonDefault) + " AS materials, " +
            Coalesce("only_affordable", LegacyIntDefault) + " AS only_affordable, " +
            Coalesce("doability", LegacyJsonDefault) + " AS doability, " +
            Coalesce("focus_pool", LegacyFocusDefault) + " AS focus_pool, " +
            Coalesce("city", "'Bridgewatch'") + " AS city, " +
            Coalesce("budget", LegacyBudgetDefault) + " AS budget, " +
            Coalesce("carry_weight", LegacyCarryWeightDefault) + " AS carry_weight, " +
            Coalesce("island_size", LegacyIslandDefault) + " AS island_size, " +
            Coalesce("tier_caps", LegacyJsonDefault) + " AS tier_caps, " +
            Coalesce("enchant_caps", LegacyJsonDefault) + " AS enchant_caps, " +
            Coalesce("spec_levels", LegacyJsonDefault) + " AS spec_levels, " +
            Coalesce("laborer_counts", LegacyJsonDefault) + " AS laborer_counts, " +
            Coalesce("preferences", LegacyJsonDefault) + " AS preferences " +
            "FROM character_profile" + rowFilter;

        string name, playerId, materials, doability, city, tierCaps, enchantCaps, specLevels,
            laborerCounts, preferences;
        long premium, walletSilver, onlyAffordable, focusPool, islandSize;
        double budget, carryWeight;
        using (var reader = read.ExecuteReader())
        {
            if (!reader.Read()) return;
            name = ReadText(reader, "name", "Unnamed");
            playerId = ReadText(reader, "player_id", "");
            premium = ReadLong(reader, "premium", 0);
            walletSilver = ReadLong(reader, "wallet_silver", 0);
            materials = ReadJson(reader, "materials");
            onlyAffordable = ReadLong(reader, "only_affordable", 0);
            doability = ReadJson(reader, "doability");
            focusPool = ReadLong(reader, "focus_pool", 30_000);
            city = ReadText(reader, "city", "Bridgewatch");
            budget = ReadDouble(reader, "budget", 1_000_000);
            carryWeight = ReadDouble(reader, "carry_weight", 400);
            islandSize = ReadLong(reader, "island_size", 1);
            tierCaps = ReadJson(reader, "tier_caps");
            enchantCaps = ReadJson(reader, "enchant_caps");
            specLevels = ReadJson(reader, "spec_levels");
            laborerCounts = ReadJson(reader, "laborer_counts");
            preferences = ReadJson(reader, "preferences");
        }

        using var migrate = _db.CreateCommand();
        migrate.CommandText = """
            INSERT OR IGNORE INTO characters
                (name, player_id, premium, wallet_silver, materials, only_affordable, doability,
                 focus_pool, city, budget, carry_weight, island_size,
                 tier_caps, enchant_caps, spec_levels, laborer_counts, preferences,
                 is_active, updated_utc)
            VALUES
                ($name, $player, $premium, $wallet, $materials, $affordable, $doability,
                 $focus, $city, $budget, $weight, $island,
                 $tiers, $enchants, $specs, $laborers, $preferences,
                 1, $updated);
            """;
        migrate.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(name) ? "Unnamed" : name);
        migrate.Parameters.AddWithValue("$player", playerId);
        migrate.Parameters.AddWithValue("$premium", premium != 0 ? 1 : 0);
        migrate.Parameters.AddWithValue("$wallet", walletSilver);
        migrate.Parameters.AddWithValue("$materials", materials);
        migrate.Parameters.AddWithValue("$affordable", onlyAffordable != 0 ? 1 : 0);
        migrate.Parameters.AddWithValue("$doability", doability);
        migrate.Parameters.AddWithValue("$focus", focusPool);
        migrate.Parameters.AddWithValue("$city", city);
        migrate.Parameters.AddWithValue("$budget", budget);
        migrate.Parameters.AddWithValue("$weight", carryWeight);
        migrate.Parameters.AddWithValue("$island", islandSize);
        migrate.Parameters.AddWithValue("$tiers", tierCaps);
        migrate.Parameters.AddWithValue("$enchants", enchantCaps);
        migrate.Parameters.AddWithValue("$specs", specLevels);
        migrate.Parameters.AddWithValue("$laborers", laborerCounts);
        migrate.Parameters.AddWithValue("$preferences", preferences);
        migrate.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        migrate.ExecuteNonQuery();

        using var account = _db.CreateCommand();
        account.CommandText =
            "UPDATE account_settings SET " +
            $"server = {LegacyScalar("server", LegacyServerDefault)}, " +
            $"premium = {LegacyScalar("premium", LegacyIntDefault)}, " +
            $"default_tax = {LegacyScalar("tax_rate", LegacyTaxDefault)} " +
            "WHERE id = 1;";
        account.ExecuteNonQuery();

        using var drop = _db.CreateCommand();
        drop.CommandText = "DROP TABLE character_profile";
        drop.ExecuteNonQuery();
    }

    private static string ReadText(SqliteDataReader reader, string column, string fallback)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal)
            ? fallback
            : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture) ?? fallback;
    }

    private static long ReadLong(SqliteDataReader reader, string column, long fallback)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal)
            ? fallback
            : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static double ReadDouble(SqliteDataReader reader, string column, double fallback)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal)
            ? fallback
            : Convert.ToDouble(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    // A legacy TEXT JSON column that is NULL or blank becomes an empty dictionary object,
    // never a string that JsonSerializer would choke on in LoadStateAsync.
    private static string ReadJson(SqliteDataReader reader, string column)
    {
        var value = ReadText(reader, column, "{}");
        return string.IsNullOrWhiteSpace(value) ? "{}" : value;
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();
}
