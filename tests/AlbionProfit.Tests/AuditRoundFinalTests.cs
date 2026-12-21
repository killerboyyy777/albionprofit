using System.Collections.Specialized;
using System.Linq;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Capture.Protocol18;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class AuditRoundFinalTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public void DeepDictionaryDescriptorIsRejectedWithoutStackOverflow()
    {
        var descriptor = new List<byte> { 20 };
        for (var i = 0; i < 100; i++) { descriptor.Add(0); descriptor.Add(20); }
        descriptor.Add(0); descriptor.Add(0);
        var payload = descriptor.ToArray();

        var exception = Record.Exception(() => Protocol18Deserializer.Deserialize(payload));

        Assert.IsType<InvalidDataException>(exception);
    }

    [Fact]
    public async Task LootCsvQuotesPacketDerivedTextFields()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-loot-csv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new EventStore(Path.Combine(root, "events.db"));
            var loot = new LootEvent("=HYPERLINK(\"x\")", "s1", Now, "T4_CLOTH", 1,
                "Looter", "", "", "Victim", "", "", false, 100);
            Assert.True(await store.AddLootAsync(loot, LootEventParser.Fingerprint(loot)));

            var path = Path.Combine(root, "loot.csv");
            await store.ExportLootsCsvAsync(path);
            var csv = await File.ReadAllTextAsync(path);
            Assert.Contains("\"'=HYPERLINK(\"\"x\"\")\"", csv);
            Assert.Contains("\"T4_CLOTH\"", csv);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task HugeRateLimitResetFallsBackInsteadOfThrowing()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:");
        var client = new AodpClient(new HttpClient(new StubHttpHandler("[]")), store,
            new AodpRateLimiter(time), time);
        using var response = new HttpResponseMessage();
        response.Headers.TryAddWithoutValidation("RateLimit-Reset", "1e19");

        var delay = client.ParseRetryDelay(response);

        Assert.NotNull(delay);
        Assert.True(delay <= TimeSpan.FromSeconds(60));
        Assert.True(delay > TimeSpan.Zero);
    }

    [Fact]
    public async Task RetentionPrunesOldRowsButKeepsOpenSessions()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-retention-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            await events.AddLootAsync(new LootEvent("old", "s1", Now.AddDays(-400), "T4_CLOTH", 1,
                "a", "", "", "b", "", "", false, 10), "old");
            await events.AddLootAsync(new LootEvent("new", "s1", Now.AddDays(-1), "T4_CLOTH", 1,
                "a", "", "", "b", "", "", false, 10), "new");
            Assert.Equal(1, await events.PruneAsync(Now.AddDays(-365)));

            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            await journal.StartSessionAsync("Alice", "old-session", Now.AddDays(-400));
            await journal.CloseSessionAsync("Alice", "old-session", Now.AddDays(-399));
            await journal.StartSessionAsync("Alice", "open-session", Now.AddDays(-400));
            await journal.PruneClosedSessionsAsync(Now.AddDays(-365));
            Assert.Equal("open-session", await journal.GetOpenSessionAsync("Alice"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RetentionDefaultsOnAndPersistsKeepForever()
    {
        Assert.True(new RetentionSettings().KeepForever == false);
        Assert.Equal(365, new RetentionSettings().Days);

        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-retention-setting-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new RetentionSettingsStore(path))
                await store.SaveAsync(new RetentionSettings { Days = 30, KeepForever = true });
            await using (var store = new RetentionSettingsStore(path))
            {
                var loaded = await store.LoadAsync();
                Assert.Equal(30, loaded.Days);
                Assert.True(loaded.KeepForever);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task JournalQueryHonoursPageLimit()
    {
        await using var store = new JournalStore(":memory:");
        var service = new JournalService(store);
        for (var i = 0; i < 5; i++)
            await service.AddAsync(new JournalEntryInput("manual", Now.AddMinutes(i), "Alice", "s1", "T4_CLOTH", 1, i, 0, ""));
        Assert.Equal(5, (await service.QueryAsync(new JournalFilter())).Count);
        Assert.Equal(2, (await service.QueryAsync(new JournalFilter(), limit: 2)).Count);
    }

    [Fact]
    public async Task LoadByCityAsyncSlicesOneQueryPerCity()
    {
        await using var store = new MarketStore(":memory:");
        var observed = DateTimeOffset.UtcNow;
        await store.UpsertQuotesAsync([
            new MarketQuote("europe", "T4_CLOTH", "Bridgewatch", 1, 100, observed, 100, observed, observed, QuoteSource.Rest, (observed + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds()),
            new MarketQuote("europe", "T4_CLOTH", "Lymhurst", 1, 200, observed, 200, observed, observed, QuoteSource.Rest, (observed + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds())
        ]);
        var prices = await SnapshotPrices.LoadByCityAsync(store, "europe", ["T4_CLOTH"], ["Bridgewatch", "Lymhurst"]);

        Assert.Equal(100, prices[MarketQuote.KeyFor("T4_CLOTH", "Bridgewatch", 1)]);
        Assert.Equal(200, prices[MarketQuote.KeyFor("T4_CLOTH", "Lymhurst", 1)]);
    }

    [Fact]
    public async Task BatchedQuoteLookupsMatchPerItemLookups()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:", time);
        var observed = time.UtcNow;
        var ids = new[] { "T4_CLOTH", "T4_WOOD", "T5_BAG" };
        var expiry = (observed + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds();
        var quotes = ids.Select((id, index) => new MarketQuote("europe", id, "Bridgewatch", 1,
            100 + index * 50, observed, 90 + index * 50, observed, observed, QuoteSource.Rest, expiry))
            .Concat(ids.Select((id, index) => new MarketQuote("europe", id, "Black Market", 1,
                0, null, 200 + index * 50, observed, observed, QuoteSource.Rest, expiry)))
            .ToArray();
        await store.UpsertQuotesAsync(quotes);

        var batched = await SnapshotPrices.LoadAsync(store, "europe", ids);
        foreach (var id in ids)
        {
            var single = await SnapshotPrices.LoadAsync(store, "europe", [id]);
            Assert.Equal(single.GetValueOrDefault(id), batched.GetValueOrDefault(id));
        }

        var batchedBuy = await SnapshotPrices.BuyOrdersAsync(store, "europe", ids, "Black Market");
        foreach (var id in ids)
        {
            var singleBuy = await SnapshotPrices.BuyOrderAsync(store, "europe", id, "Black Market");
            Assert.Equal(singleBuy, batchedBuy.GetValueOrDefault(id));
        }
    }

    [Fact]
    public async Task JournalDefaultQueryIsUnlimitedAndExportWritesEveryRow()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-journal-all-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "journal.db");
            await using (var store = new JournalStore(path))
            {
                var service = new JournalService(store);
                for (var i = 0; i < 5; i++)
                    await service.AddAsync(new JournalEntryInput("manual", Now.AddMinutes(i), "Alice", "s1",
                        "T4_CLOTH", 1, i + 1, 0, ""));
                Assert.Equal(5, (await service.QueryAsync(new JournalFilter())).Count);
                var csv = Path.Combine(root, "journal.csv");
                Assert.Equal(5, await service.ExportCsvAsync(csv, new JournalFilter()));
                Assert.Equal(6, (await File.ReadAllLinesAsync(csv)).Length);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task LoadByCityDoesNotBorrowAnotherCitysPriceForMissingCity()
    {
        await using var store = new MarketStore(":memory:");
        var observed = DateTimeOffset.UtcNow;
        var expiry = (observed + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds();
        await store.UpsertQuotesAsync([
            new MarketQuote("europe", "T4_CLOTH", "Bridgewatch", 1, 100, observed, 100, observed, observed, QuoteSource.Rest, expiry),
            new MarketQuote("europe", "T4_CLOTH", "Lymhurst", 1, 300, observed, 300, observed, observed, QuoteSource.Rest, expiry)
        ]);
        var prices = await SnapshotPrices.LoadByCityAsync(store, "europe", ["T4_CLOTH"],
            ["Bridgewatch", "Lymhurst", "Martlock"]);
        // A city without its own quote is missing (0), never the item minimum (100).
        Assert.Equal(0, prices[MarketQuote.KeyFor("T4_CLOTH", "Martlock", 1)]);
        Assert.Equal(100, prices[MarketQuote.KeyFor("T4_CLOTH", "Bridgewatch", 1)]);
        Assert.Equal(300, prices[MarketQuote.KeyFor("T4_CLOTH", "Lymhurst", 1)]);
    }

    [Fact]
    public async Task MissingCityQuoteReadsZeroInsteadOfCrossCityMinimum()
    {
        // Finding 1: T5_BAG has no Thetford quote, but a Lymhurst ask of 10,000 and a
        // Bridgewatch ask of 12,000. The old LoadAsync(Thetford) returned 10,000 (the
        // cross-city min) and LoadByCityAsync(Thetford) returned 12,000. Both must be 0.
        await using var store = new MarketStore(":memory:");
        var observed = DateTimeOffset.UtcNow;
        var expiry = (observed + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds();
        await store.UpsertQuotesAsync([
            new MarketQuote("europe", "T5_BAG", "Lymhurst", 1, 10000, observed, 10000, observed, observed, QuoteSource.Rest, expiry),
            new MarketQuote("europe", "T5_BAG", "Bridgewatch", 1, 12000, observed, 12000, observed, observed, QuoteSource.Rest, expiry)
        ]);

        var single = await SnapshotPrices.LoadAsync(store, "europe", ["T5_BAG"], "Thetford");
        Assert.Equal(0, single.GetValueOrDefault("T5_BAG"));

        var byCity = await SnapshotPrices.LoadByCityAsync(store, "europe", ["T5_BAG"],
            ["Thetford", "Lymhurst", "Bridgewatch"]);
        Assert.Equal(0, byCity[MarketQuote.KeyFor("T5_BAG", "Thetford", 1)]);
        Assert.Equal(10000, byCity[MarketQuote.KeyFor("T5_BAG", "Lymhurst", 1)]);
        Assert.Equal(12000, byCity[MarketQuote.KeyFor("T5_BAG", "Bridgewatch", 1)]);
    }

    [Fact]
    public async Task SnapshotReadsTreatQuotesOlderThanTheSharedTwoHourRuleAsMissing()
    {
        // Finding 5: one staleness rule (PriceStaleness.MaxAge = 2 h) for all four reads,
        // matching the flip scanner. A 3 h quote is missing by default, but an explicit
        // maxAge can widen the window. MarketStore's own 24 h cleaner still admits it.
        await using var store = new MarketStore(":memory:");
        var now = DateTimeOffset.UtcNow;
        var staleAt = now - TimeSpan.FromHours(3);
        var expiry = (now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds();
        await store.UpsertQuotesAsync([
            new MarketQuote("europe", "T4_CLOTH", "Bridgewatch", 1,
                1000, staleAt, 1000, staleAt, staleAt, QuoteSource.Rest, expiry),
            new MarketQuote("europe", "T4_CLOTH", "Black Market", 1,
                0, null, 1800, staleAt, staleAt, QuoteSource.Rest, expiry)
        ]);

        Assert.Equal(TimeSpan.FromHours(2), SnapshotPrices.PriceStaleness.MaxAge);

        // Default rule: every read treats the stale quote as missing.
        Assert.Equal(0, (await SnapshotPrices.LoadAsync(store, "europe", ["T4_CLOTH"]))
            .GetValueOrDefault("T4_CLOTH"));
        Assert.Equal(0, (await SnapshotPrices.LoadByCityAsync(store, "europe", ["T4_CLOTH"], ["Bridgewatch"]))
            [MarketQuote.KeyFor("T4_CLOTH", "Bridgewatch", 1)]);
        Assert.Equal(0, await SnapshotPrices.BuyOrderAsync(store, "europe", "T4_CLOTH", "Black Market"));
        Assert.Equal(0, (await SnapshotPrices.BuyOrdersAsync(store, "europe", ["T4_CLOTH"], "Black Market"))
            .GetValueOrDefault("T4_CLOTH"));

        // The optional, backward-compatible parameter widens the same rule.
        var widened = TimeSpan.FromHours(6);
        Assert.Equal(1000, (await SnapshotPrices.LoadAsync(store, "europe", ["T4_CLOTH"], null, default, widened))
            .GetValueOrDefault("T4_CLOTH"));
        Assert.Equal(1000, (await SnapshotPrices.LoadByCityAsync(store, "europe", ["T4_CLOTH"],
            ["Bridgewatch"], default, widened))[MarketQuote.KeyFor("T4_CLOTH", "Bridgewatch", 1)]);
        Assert.Equal(1800, await SnapshotPrices.BuyOrderAsync(store, "europe", "T4_CLOTH", "Black Market",
            default, widened));
        Assert.Equal(1800, (await SnapshotPrices.BuyOrdersAsync(store, "europe", ["T4_CLOTH"],
            "Black Market", default, widened)).GetValueOrDefault("T4_CLOTH"));
    }

    [Fact]
    public async Task CityBidsBelowTheNormalFloorAreNotZeroed()
    {
        // Finding 11: the 0.5× below-floor rule is ask-only. A city bid of 400 against a
        // 1000 normal is a legitimate order, but a 400 ask is still rejected as bad data.
        await using var store = new MarketStore(":memory:");
        var now = DateTimeOffset.UtcNow;
        await store.SetNormalsAsync("europe", [new MarketNormal("europe", "T4_CLOTH", 1, 1000, 500, now)]);
        await store.UpsertQuotesAsync([
            new MarketQuote("europe", "T4_CLOTH", "Bridgewatch", 1,
                400, now, 400, now, now, QuoteSource.Rest, (now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds())
        ]);

        var quote = Assert.Single(await store.GetQuotesAsync("europe", ["T4_CLOTH"], ["Bridgewatch"], [1]));
        Assert.Equal(0, quote.SellPriceMin); // ask rule unchanged
        Assert.Equal(400, quote.BuyPriceMax); // bid kept, not zeroed by below-floor
    }

    [Fact]
    public async Task RetentionRemovesExpiredSessionEntriesAndBuckets()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-session-prune-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new JournalStore(path))
            {
                await store.StartSessionAsync("Alice", "old", Now.AddDays(-400));
                await store.CloseSessionAsync("Alice", "old", Now.AddDays(-399));
                await store.AddAsync(new NewJournalEntry(Now.AddDays(-400), "old", "manual", "T4_CLOTH",
                    ProfitBasis.Realized, 1, 100, 0, ""), "Alice", "old");
                await store.StartSessionAsync("Alice", "open", Now.AddDays(-400));
                await store.PruneSessionsWithEntriesAsync(Now.AddDays(-365));

                Assert.Empty(await store.QueryDetailedAsync(session: "old"));
                Assert.Equal("open", await store.GetOpenSessionAsync("Alice"));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MigrationForcesBucketRebuildEvenWhenMarkerIsSet()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-migration-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(ts_ms INTEGER, ts_iso TEXT, session_id TEXT, character_name TEXT,
                        year INTEGER, month INTEGER, module TEXT, item_id TEXT, basis TEXT, quantity REAL,
                        revenue REAL, cost REAL, profit REAL, note TEXT, kind TEXT);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT, character_name TEXT,
                        entries INTEGER, profit REAL, revenue REAL, cost REAL, updated_ts_ms INTEGER,
                        PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT, closed_utc TEXT,
                        PRIMARY KEY(character_name, session_id));
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                    """;
                command.ExecuteNonQuery();
            }
            await using (var store = new JournalStore(path))
            {
                using var check = new Microsoft.Data.Sqlite.SqliteConnection(
                    new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString());
                check.Open();
                using var command = check.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('journal_entries') WHERE name = 'realized_silver'";
                Assert.Equal(1L, (long) command.ExecuteScalar()!);
                command.CommandText = "SELECT value FROM journal_meta WHERE name = 'buckets_built'";
                Assert.Equal("1", command.ExecuteScalar() as string);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly after checkpoint */ }
        }
    }

    [Fact]
    public async Task PruneOnlyDeletesTheCharacterThatOwnsTheExpiredSession()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-shared-session-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new JournalStore(path))
            {
                await store.StartSessionAsync("Alice", "shared", Now.AddDays(-400));
                await store.CloseSessionAsync("Alice", "shared", Now.AddDays(-399));
                await store.StartSessionAsync("Bob", "shared", Now.AddDays(-400));
                await store.AddAsync(new NewJournalEntry(Now.AddDays(-400), "shared", "manual", "T4_CLOTH",
                    ProfitBasis.Realized, 1, 100, 0, ""), "Alice", "shared");
                await store.AddAsync(new NewJournalEntry(Now.AddDays(-399), "shared", "manual", "T4_WOOD",
                    ProfitBasis.Realized, 1, 250, 0, ""), "Bob", "shared");

                await store.PruneSessionsWithEntriesAsync(Now.AddDays(-365));

                Assert.Empty(await store.QueryDetailedAsync(character: "Alice", session: "shared"));
                Assert.Single(await store.QueryDetailedAsync(character: "Bob", session: "shared"));
                Assert.Equal("shared", await store.GetOpenSessionAsync("Bob"));
                var summary = await store.GetSummaryAsync(JournalPeriod.All, "all");
                Assert.Equal(250, summary.RealizedProfit); // buckets rebuilt in the same pass
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public async Task SummaryCoversEntriesBeyondTheGridPage()
    {
        await using var store = new JournalStore(":memory:");
        var service = new JournalService(store);
        for (var i = 0; i < JournalViewModel.PageSize + 5; i++)
            await service.AddAsync(new JournalEntryInput("manual", Now.AddMinutes(i), "Alice", "s1",
                "T4_CLOTH", 1, 1, 0, ""));
        var expected = await service.SummaryAsync(new JournalFilter());
        var (rows, summary) = await JournalViewModel.LoadPageAsync(service, new JournalFilter(),
            JournalViewModel.PageSize);
        Assert.Equal(JournalViewModel.PageSize, rows.Count); // grid shows one page
        Assert.Equal(expected.Count, summary.Count); // KPI strip covers every row
        Assert.Equal(expected.Realized, summary.Realized);
    }

    [Fact]
    public async Task LegacyEntriesAreBackfilledAndPrunedWithTheirCharacter()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-legacy-orphan-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER, ts_iso TEXT,
                        session_id TEXT, year INTEGER, month INTEGER, module TEXT, item_id TEXT, basis TEXT,
                        quantity REAL, revenue REAL, cost REAL, profit REAL, note TEXT, kind TEXT);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT, character_name TEXT,
                        entries INTEGER, profit REAL, revenue REAL, cost REAL, updated_ts_ms INTEGER,
                        PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT,
                        closed_utc TEXT, PRIMARY KEY(character_name, session_id));
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                    INSERT INTO journal_sessions VALUES ('Alice', 'old', '2025-01-01T00:00:00Z', '2025-01-02T00:00:00Z');
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, year, month, module, item_id, basis,
                        quantity, revenue, cost, profit, note, kind) VALUES (1735689600000, '2025-01-01T00:00:00Z', 'old', 2025, 1,
                        'manual', 'T4_CLOTH', 'Realized', 1, 100, 0, 100, '', 'manual');
                    """;
                command.ExecuteNonQuery();
            }
            await using (var store = new JournalStore(path))
            {
                Assert.Single(await store.QueryDetailedAsync(character: "Alice", session: "old"));
                await store.PruneSessionsWithEntriesAsync(Now.AddDays(-365));
                Assert.Empty(await store.QueryDetailedAsync(session: "old"));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public void OptimizerDiscardsLoadsThatStraddleACharacterSwitch()
    {
        Assert.True(OptimizerViewModel.IsCurrent(3, 3, weightsLoaded: true));
        Assert.False(OptimizerViewModel.IsCurrent(3, 4, weightsLoaded: true)); // switch during await
        Assert.False(OptimizerViewModel.IsCurrent(3, 3, weightsLoaded: false)); // reload aborted
    }

    [Fact]
    public async Task AmbiguousLegacySessionIsNotAttributedOrDeleted()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-ambiguous-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER, ts_iso TEXT,
                        session_id TEXT, year INTEGER, month INTEGER, module TEXT, item_id TEXT, basis TEXT,
                        quantity REAL, revenue REAL, cost REAL, profit REAL, note TEXT, kind TEXT);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT, character_name TEXT,
                        entries INTEGER, profit REAL, revenue REAL, cost REAL, updated_ts_ms INTEGER,
                        PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT,
                        closed_utc TEXT, PRIMARY KEY(character_name, session_id));
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                    INSERT INTO journal_sessions VALUES ('Alice', 'shared', '2025-01-01T00:00:00Z', '2025-01-02T00:00:00Z');
                    INSERT INTO journal_sessions VALUES ('Bob', 'shared', '2025-01-01T00:00:00Z', NULL);
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, year, month, module, item_id, basis,
                        quantity, revenue, cost, profit, note, kind) VALUES (1735689600000,
                        '2025-01-01T00:00:00Z', 'shared', 2025, 1, 'manual', 'T4_CLOTH', 'Realized',
                        1, 100, 0, 100, '', 'manual');
                    """;
                command.ExecuteNonQuery();
            }
            await using (var store = new JournalStore(path))
            {
                Assert.Single(await store.QueryDetailedAsync(session: "shared")); // still present, un-attributed
                await store.PruneSessionsWithEntriesAsync(Now.AddDays(-365));
                Assert.Single(await store.QueryDetailedAsync(session: "shared")); // Bob's open session protected it
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public async Task BackfillRunsForEmptyCharactersEvenWithoutColumnMigration()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-backfill-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new JournalStore(path))
            {
                await store.StartSessionAsync("Alice", "s1", Now.AddDays(-2));
                await store.AddAsync(new NewJournalEntry(Now.AddDays(-2), "s1", "manual", "T4_CLOTH",
                    ProfitBasis.Realized, 1, 100, 0, "")); // character defaults to ''
            }
            await using (var store = new JournalStore(path))
            {
                Assert.Single(await store.QueryDetailedAsync(character: "Alice", session: "s1"));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public async Task BestItemTiePrefersNewestEntry()
    {
        await using var store = new JournalStore(":memory:");
        var service = new JournalService(store);
        await service.AddAsync(new JournalEntryInput("manual", Now.AddMinutes(-2), "Alice", "s1", "OLD_ITEM", 1, 50, 0, ""));
        await service.AddAsync(new JournalEntryInput("manual", Now.AddMinutes(-1), "Alice", "s1", "NEW_ITEM", 1, 50, 0, ""));
        Assert.Equal("NEW_ITEM", (await service.SummaryAsync(new JournalFilter())).BestItem);
    }

    [Fact]
    public async Task SummaryHonoursSessionFilterAndRejectsLooseYearKeys()
    {
        await using var store = new JournalStore(":memory:");
        var service = new JournalService(store);
        for (var i = 0; i < 6; i++)
            await service.AddAsync(new JournalEntryInput("manual", Now.AddMinutes(i), "Alice", "s1", "T4_CLOTH", 1, 1, 0, ""));
        await service.AddAsync(new JournalEntryInput("manual", Now, "Alice", "s2", "T4_WOOD", 1, 9, 0, ""));

        Assert.Equal(6, (await service.SummaryAsync(new JournalFilter(Session: "s1"))).Count);
        Assert.Equal(0, (await service.SummaryAsync(new JournalFilter(JournalPeriod.Session, ""))).Count);
        // No session key at all must match QueryDetailedAsync's unpredicated grid (all rows).
        Assert.Equal(7, (await service.SummaryAsync(new JournalFilter(JournalPeriod.Session))).Count);
        Assert.Equal(0, (await service.SummaryAsync(new JournalFilter(JournalPeriod.Year, " 2026"))).Count);
    }

    [Fact]
    public async Task BackfillIgnoresNullCharacterRowsWithoutViolatingNotNull()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-null-char-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER, ts_iso TEXT,
                        session_id TEXT, year INTEGER, month INTEGER, module TEXT, item_id TEXT, basis TEXT,
                        quantity REAL, revenue REAL, cost REAL, profit REAL, note TEXT, kind TEXT);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT, character_name TEXT,
                        entries INTEGER, profit REAL, revenue REAL, cost REAL, updated_ts_ms INTEGER,
                        PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT, closed_utc TEXT);
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                    INSERT INTO journal_sessions VALUES (NULL, 'mix', '2025-01-01T00:00:00Z', NULL);
                    INSERT INTO journal_sessions VALUES ('Alice', 'mix', '2025-01-01T00:00:00Z', NULL);
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, year, month, module, item_id, basis,
                        quantity, revenue, cost, profit, note, kind) VALUES (1735689600000,
                        '2025-01-01T00:00:00Z', 'mix', 2025, 1, 'manual', 'T4_CLOTH', 'Realized',
                        1, 100, 0, 100, '', 'manual');
                    """;
                command.ExecuteNonQuery();
            }
            await using var store = new JournalStore(path);
            var row = Assert.Single(await store.QueryDetailedAsync(session: "mix"));
            // NULL is its own owner, so the entry stays unattributed and undeletable.
            Assert.Equal("", row.CharacterId);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public async Task PruneKeepsAmbiguousUnattributedEntryEvenAfterBothSessionsExpire()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-stale-ambiguity-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new JournalStore(path))
            {
                await store.StartSessionAsync("Alice", "both", Now.AddDays(-400));
                await store.CloseSessionAsync("Alice", "both", Now.AddDays(-399));
                await store.StartSessionAsync("Bob", "both", Now.AddDays(-400));
                await store.CloseSessionAsync("Bob", "both", Now.AddDays(-399));
                await store.AddAsync(new NewJournalEntry(Now.AddDays(-400), "both", "manual", "T4_CLOTH",
                    ProfitBasis.Realized, 1, 100, 0, ""));

                await store.PruneSessionsWithEntriesAsync(Now.AddDays(-365));
                Assert.Single(await store.QueryDetailedAsync(session: "both")); // never deleted
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public async Task PruneSkipsNullOwnerSessionsInsteadOfThrowing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-null-owner-prune-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER, ts_iso TEXT,
                        session_id TEXT, character_name TEXT, year INTEGER, month INTEGER, module TEXT, item_id TEXT,
                        basis TEXT, quantity REAL, revenue REAL, cost REAL, profit REAL, note TEXT, kind TEXT,
                        group_id TEXT, realized_silver REAL, projected_silver REAL);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT, character_name TEXT,
                        entries INTEGER, profit REAL, revenue REAL, cost REAL, updated_ts_ms INTEGER,
                        PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT, closed_utc TEXT);
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                    INSERT INTO journal_sessions VALUES (NULL, 'mix', '2025-01-01T00:00:00Z', '2025-01-02T00:00:00Z');
                    INSERT INTO journal_sessions VALUES ('Alice', 'mix', '2025-01-01T00:00:00Z', NULL);
                    """;
                command.ExecuteNonQuery();
            }

            await using (var store = new JournalStore(path))
                await store.PruneSessionsWithEntriesAsync(Now.AddDays(-365)); // must not throw

            using (var check = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                check.Open();
                using var command = check.CreateCommand();
                command.CommandText =
                    "SELECT COUNT(*) FROM journal_sessions WHERE character_name IS NULL AND session_id = 'mix'";
                Assert.Equal(1L, (long) command.ExecuteScalar()!);
                command.CommandText =
                    "SELECT COUNT(*) FROM journal_sessions WHERE character_name = 'Alice' AND closed_utc IS NULL";
                Assert.Equal(1L, (long) command.ExecuteScalar()!);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public async Task NullOwnerIsCountedSoUnattributedEntrySurvivesNamedExpiredSession()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-null-owner-count-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER, ts_iso TEXT,
                        session_id TEXT, character_name TEXT, year INTEGER, month INTEGER, module TEXT, item_id TEXT,
                        basis TEXT, quantity REAL, revenue REAL, cost REAL, profit REAL, note TEXT, kind TEXT,
                        group_id TEXT, realized_silver REAL, projected_silver REAL);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT, character_name TEXT,
                        entries INTEGER, profit REAL, revenue REAL, cost REAL, updated_ts_ms INTEGER,
                        PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT, closed_utc TEXT);
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                    INSERT INTO journal_sessions VALUES (NULL, 'mix', '2025-01-01T00:00:00Z', NULL);
                    INSERT INTO journal_sessions VALUES ('Alice', 'mix', '2025-01-01T00:00:00Z', '2025-01-02T00:00:00Z');
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month, module,
                        item_id, basis, quantity, revenue, cost, profit, note, kind, group_id,
                        realized_silver, projected_silver) VALUES (1735689600000, '2025-01-01T00:00:00Z',
                        'mix', '', 2025, 1, 'manual', 'T4_CLOTH', 'Realized', 1, 100, 0, 100, '', 'manual',
                        'g1', 100, 0);
                    """;
                command.ExecuteNonQuery();
            }
            await using (var store = new JournalStore(path))
            {
                Assert.Single(await store.QueryDetailedAsync(character: "", session: "mix"));
                await store.PruneSessionsWithEntriesAsync(Now.AddDays(-365));
                Assert.Single(await store.QueryDetailedAsync(session: "mix")); // NULL owner protected it
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public async Task RebuildToleratesNullEntryCharacterAndSession()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-null-entry-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER, ts_iso TEXT,
                        session_id TEXT, character_name TEXT, year INTEGER, month INTEGER, module TEXT, item_id TEXT,
                        basis TEXT, quantity REAL, revenue REAL, cost REAL, profit REAL, note TEXT, kind TEXT,
                        group_id TEXT, realized_silver REAL, projected_silver REAL);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT, character_name TEXT,
                        entries INTEGER, profit REAL, revenue REAL, cost REAL, updated_ts_ms INTEGER,
                        PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT, closed_utc TEXT,
                        PRIMARY KEY(character_name, session_id));
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month, module,
                        item_id, basis, quantity, revenue, cost, profit, note, kind, group_id,
                        realized_silver, projected_silver) VALUES
                        (1735689600000, '2025-01-01T00:00:00Z', NULL, NULL, 2025, 1, 'manual', 'T4_CLOTH',
                         'Realized', 1, 100, 0, 100, '', 'manual', 'g1', 100, 0),
                        (1735776000000, '2025-01-02T00:00:00Z', 's1', NULL, 2025, 1, 'manual', 'T4_WOOD',
                         'Realized', 1, 50, 0, 50, '', 'manual', 'g2', 50, 0);
                    """;
                command.ExecuteNonQuery();
            }
            await using (var store = new JournalStore(path))
            {
                var summary = await store.GetSummaryAsync(JournalPeriod.All, "all");
                Assert.Equal(150, summary.RealizedProfit);
                Assert.Equal(2, summary.Entries);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public async Task NullAndEmptyCharacterRowsAgreeBetweenSummaryAndGrid()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-null-empty-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER, ts_iso TEXT,
                        session_id TEXT, character_name TEXT, year INTEGER, month INTEGER, module TEXT, item_id TEXT,
                        basis TEXT, quantity REAL, revenue REAL, cost REAL, profit REAL, note TEXT, kind TEXT,
                        group_id TEXT, realized_silver REAL, projected_silver REAL);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT, character_name TEXT,
                        entries INTEGER, profit REAL, revenue REAL, cost REAL, updated_ts_ms INTEGER,
                        PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT, closed_utc TEXT,
                        PRIMARY KEY(character_name, session_id));
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '0');
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month, module,
                        item_id, basis, quantity, revenue, cost, profit, note, kind, group_id,
                        realized_silver, projected_silver) VALUES
                        (1735689600000, '2025-01-01T00:00:00Z', 's1', NULL, 2025, 1, 'manual', 'T4_CLOTH',
                         'Realized', 1, 10, 0, 10, '', 'manual', 'g1', 10, 0),
                        (1735776000000, '2025-01-02T00:00:00Z', 's1', '', 2025, 1, 'manual', 'T4_CLOTH',
                         'Realized', 1, 20, 0, 20, '', 'manual', 'g2', 20, 0),
                        (1735862400000, '2025-01-03T00:00:00Z', 's1', '', 2025, 1, 'manual', 'T4_CLOTH',
                         'Realized', 1, 5, 0, 5, '', 'manual', 'g3', 5, 0);
                    """;
                command.ExecuteNonQuery();
            }
            await using (var store = new JournalStore(path))
            {
                var summary = await store.GetSummaryAsync(JournalPeriod.All, "all", "");
                Assert.Equal(3, summary.Entries);
                Assert.Equal(35, summary.RealizedProfit);
                Assert.Equal(3, (await store.ListAsync(JournalPeriod.All, "all", "")).Count);
                Assert.Equal(3, (await store.QueryDetailedAsync()).Count); // no NULL-read exception
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public async Task NullCharacterEntryBackfillsAndPrunesWithNamedOwner()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-null-backfill-prune-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER, ts_iso TEXT,
                        session_id TEXT, character_name TEXT, year INTEGER, month INTEGER, module TEXT, item_id TEXT,
                        basis TEXT, quantity REAL, revenue REAL, cost REAL, profit REAL, note TEXT, kind TEXT,
                        group_id TEXT, realized_silver REAL, projected_silver REAL);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT, character_name TEXT,
                        entries INTEGER, profit REAL, revenue REAL, cost REAL, updated_ts_ms INTEGER,
                        PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT, closed_utc TEXT);
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                    INSERT INTO journal_sessions VALUES ('Alice', 'old', '2025-01-01T00:00:00Z', '2025-01-02T00:00:00Z');
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month, module,
                        item_id, basis, quantity, revenue, cost, profit, note, kind, group_id,
                        realized_silver, projected_silver) VALUES (1735689600000, '2025-01-01T00:00:00Z',
                        'old', NULL, 2025, 1, 'manual', 'T4_CLOTH', 'Realized', 1, 100, 0, 100, '', 'manual',
                        'g1', 100, 0);
                    """;
                command.ExecuteNonQuery();
            }
            await using (var store = new JournalStore(path))
            {
                Assert.Single(await store.QueryDetailedAsync(character: "Alice", session: "old"));
                await store.PruneSessionsWithEntriesAsync(Now.AddDays(-365));
                Assert.Empty(await store.QueryDetailedAsync(session: "old"));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public async Task NullSessionIdCannotBeAttributedToAnExpiredEmptySession()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-null-session-key-{Guid.NewGuid():N}.db");
        try
        {
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    CREATE TABLE journal_entries(id INTEGER PRIMARY KEY AUTOINCREMENT, ts_ms INTEGER, ts_iso TEXT,
                        session_id TEXT, character_name TEXT, year INTEGER, month INTEGER, module TEXT, item_id TEXT,
                        basis TEXT, quantity REAL, revenue REAL, cost REAL, profit REAL, note TEXT, kind TEXT,
                        group_id TEXT, realized_silver REAL, projected_silver REAL);
                    CREATE TABLE journal_period_totals(period TEXT, period_key TEXT, basis TEXT, character_name TEXT,
                        entries INTEGER, profit REAL, revenue REAL, cost REAL, updated_ts_ms INTEGER,
                        PRIMARY KEY(period, period_key, basis, character_name));
                    CREATE TABLE journal_sessions(character_name TEXT, session_id TEXT, started_utc TEXT, closed_utc TEXT);
                    CREATE TABLE journal_meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO journal_meta(name, value) VALUES ('buckets_built', '1');
                    INSERT INTO journal_sessions VALUES (NULL, NULL, '2025-01-01T00:00:00Z', NULL);
                    INSERT INTO journal_sessions VALUES ('Alice', '', '2025-01-01T00:00:00Z', '2025-01-02T00:00:00Z');
                    INSERT INTO journal_entries(ts_ms, ts_iso, session_id, character_name, year, month, module,
                        item_id, basis, quantity, revenue, cost, profit, note, kind, group_id,
                        realized_silver, projected_silver) VALUES (1735689600000, '2025-01-01T00:00:00Z',
                        NULL, NULL, 2025, 1, 'manual', 'T4_CLOTH', 'Realized', 1, 100, 0, 100, '', 'manual',
                        'g1', 100, 0);
                    """;
                command.ExecuteNonQuery();
            }
            await using (var store = new JournalStore(path))
            {
                var row = Assert.Single(await store.QueryDetailedAsync(session: ""));
                Assert.Equal("", row.CharacterId); // not attributed to Alice
                await store.PruneSessionsWithEntriesAsync(Now.AddDays(-365));
                Assert.Single(await store.QueryDetailedAsync(session: "")); // survives
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); }
            catch (IOException) { /* handle may linger briefly */ }
        }
    }

    [Fact]
    public void ResettableCollectionRaisesOneReset()
    {
        var collection = new ResettableCollection<int>();
        var events = 0;
        collection.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) events++;
        };

        collection.ResetWith([1, 2, 3]);

        Assert.Equal(3, collection.Count);
        Assert.Equal(1, events);
    }
}
