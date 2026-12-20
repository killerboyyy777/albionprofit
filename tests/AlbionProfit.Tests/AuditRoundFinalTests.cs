using System.Collections.Specialized;
using System.Linq;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Capture.Protocol18;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Services;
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
