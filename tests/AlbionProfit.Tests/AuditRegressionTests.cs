using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class AuditRegressionTests
{
    [Fact]
    public async Task ConcurrentAcquireNeverDoubleConsumes()
    {
        var time = new FakeTimeSource();
        var limiter = new AodpRateLimiter(time, requestsPerMinute: 3, requestsPerFiveMinutes: 100);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var tasks = Enumerable.Range(0, 10).Select(_ => Task.Run(async () =>
        {
            try { await limiter.AcquireAsync(cts.Token); return true; }
            catch (OperationCanceledException) { return false; }
        })).ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.Equal(3, results.Count(result => result));
    }

    [Fact]
    public async Task RestWriteNeverDowngradesAFreshLiveQuote()
    {
        await using var store = new MarketStore(":memory:");
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        await store.UpsertQuotesAsync([new MarketQuote("europe", "T4_CLOTH", "Bridgewatch", 1,
            500, now, 700, now, now, QuoteSource.Live,
            (now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds(), "Alice")]);

        await store.UpsertRestQuotesAsync([new MarketQuote("europe", "T4_CLOTH", "Bridgewatch", 1,
            9999, now, 9999, now, now, QuoteSource.Rest,
            (now + TimeSpan.FromMinutes(10)).ToUnixTimeMilliseconds())],
            now.ToUnixTimeMilliseconds());

        var quote = Assert.Single(await store.GetQuotesAsync("europe", ["T4_CLOTH"], ["Bridgewatch"], [1]));
        Assert.Equal(QuoteSource.Live, quote.Source);
        Assert.Equal(500, quote.SellPriceMin);
        Assert.Equal("Alice", quote.CharacterName);
    }

    [Fact]
    public async Task UpsertUpdatesCharacterAndPrunesExpiredRows()
    {
        await using var store = new MarketStore(":memory:");
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        await store.UpsertQuotesAsync([new MarketQuote("europe", "T4_CLOTH", "Bridgewatch", 1,
            100, now, 0, now, now, QuoteSource.Rest,
            (now - TimeSpan.FromHours(2)).ToUnixTimeMilliseconds(), "Old")]);
        await store.UpsertQuotesAsync([new MarketQuote("europe", "T4_CLOTH", "Bridgewatch", 1,
            200, now, 0, now, now, QuoteSource.Rest,
            (now + TimeSpan.FromMinutes(10)).ToUnixTimeMilliseconds(), "New")]);

        var quote = Assert.Single(await store.GetQuotesAsync("europe", ["T4_CLOTH"], ["Bridgewatch"], [1]));
        Assert.Equal("New", quote.CharacterName);
    }

    [Fact]
    public async Task NormalsAreScopedByServer()
    {
        await using var store = new MarketStore(":memory:");
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        await store.SetNormalsAsync("europe", [new MarketNormal("europe", "T4_CLOTH", 1, 1000, 500, now)]);
        Assert.Single(await store.GetNormalsAsync("europe"));
        Assert.Empty(await store.GetNormalsAsync("asia"));
    }

    [Fact]
    public async Task LegacyJournalRowsGetIndividualGroupIds()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-groups-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new AlbionProfit.App.Journal.JournalStore(path))
            {
                await store.AddAsync(new AlbionProfit.App.Journal.NewJournalEntry(
                    DateTimeOffset.UtcNow, "s1", "Wallet", "SILVER",
                    AlbionProfit.App.Journal.ProfitBasis.Realized, 1, 10, 0, "legacy"));
            }
            await using (var store = new AlbionProfit.App.Journal.JournalStore(path))
            {
                var rows = await store.QueryDetailedAsync();
                Assert.Single(rows);
                Assert.NotEqual("", rows[0].GroupId);
                Assert.Equal(1, await store.DeleteGroupAsync(rows[0].GroupId));
            }
            await using (var reopened = new AlbionProfit.App.Journal.JournalStore(path))
                Assert.Empty(await reopened.QueryDetailedAsync());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ConcurrentDetectedSwitchesOpenOnlyOneSession()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-switch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new AlbionProfit.App.Profile.ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new AlbionProfit.App.Profile.CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new AlbionProfit.App.Profile.CharacterProfile { Name = "Bob" });
            await using var journal = new AlbionProfit.App.Journal.JournalStore(Path.Combine(root, "journal.db"));
            var journalService = new AlbionProfit.App.Journal.JournalService(journal);
            var state = await profiles.LoadStateAsync();
            var vm = new AlbionProfit.App.Profile.ProfileViewModel(profiles, state);
            using var tracker = new AlbionProfit.App.Profile.CharacterSessionTracker(profiles, vm, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");

            await Task.WhenAll(
                tracker.DetectedChangeAsync("Bob"),
                tracker.DetectedChangeAsync("Bob"),
                tracker.DetectedChangeAsync("Alice"));

            Assert.Equal("Alice", tracker.CurrentCharacter);
            Assert.NotNull(await journal.GetOpenSessionAsync("Alice"));
            Assert.Null(await journal.GetOpenSessionAsync("Bob"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task QuotesUseTheInjectedClockForStaleness()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:", time);
        await store.UpsertQuotesAsync([new MarketQuote("europe", "T4_CLOTH", "Bridgewatch", 1,
            1000, now.AddHours(-25), 1000, now.AddHours(-25), now, QuoteSource.Rest,
            (now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds())]);

        var quote = Assert.Single(await store.GetQuotesAsync("europe", ["T4_CLOTH"], ["Bridgewatch"], [1]));
        Assert.Equal(0, quote.SellPriceMin);
        Assert.Equal(0, quote.BuyPriceMax);
    }
}

