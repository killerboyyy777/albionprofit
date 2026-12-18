using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class MarketScannerTests
{
    private const string ItemId = "T4_CLOTH";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static async Task<ItemCatalog> CatalogAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Items),
            """[{"UniqueName":"T4_CLOTH","LocalizedNames":{"EN-US":"Fine Cloth"}}]""");
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.World), "[]");
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.JournalItems),
            """{"items":[],"resval":{"T4_CLOTH":16}}""");

        var options = new DatasetOptions
        {
            DataDirectory = directory,
            Sources = new Dictionary<string, string>
            {
                [DatasetNames.Items] = "fixture://items",
                [DatasetNames.World] = "fixture://world",
                [DatasetNames.JournalItems] = "fixture://journal"
            }
        };
        return await ItemCatalog.LoadAsync(new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), options));
    }

    [Fact]
    public async Task BlackMarketUsesOrderbookWhenTheSnapshotHasNoQuote()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-scan-{Guid.NewGuid():N}");
        try
        {
            var catalog = await CatalogAsync(Path.Combine(root, "data"));
            var handler = new StubHttpHandler(request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url.Contains("/orderbook/"))
                    return StubHttpHandler.Json(
                        """[{"item_id":"T4_CLOTH","city":"Caerleon","quality":1,"sell":[{"price":1000,"amount":5,"updated_at":"2026-12-18T11:55:00"}],"buy":[]},{"item_id":"T4_CLOTH","city":"Black Market","quality":1,"sell":[],"buy":[{"price":2000,"amount":8,"updated_at":"2026-12-18T11:55:00"}]}]""");
                return StubHttpHandler.Json(
                    """[{"location":"Caerleon","item_id":"T4_CLOTH","quality":1,"data":[{"item_count":500,"avg_price":1200,"timestamp":"2026-12-17T00:00:00"}]}]""");
            });
            var time = new FakeTimeSource();
            await using var store = new MarketStore(":memory:");
            var client = new AodpClient(new HttpClient(handler), store, new AodpRateLimiter(time), time);
            var scanner = new BlackMarketScanner(store, client, catalog, time);

            var results = await scanner.ScanAsync("europe", [ItemId], new AccountSettings(),
                new CharacterProfile(), TimeSpan.FromHours(1), TimeSpan.FromMinutes(10));

            var result = Assert.Single(results);
            Assert.True(result.IsAllowed);
            Assert.Equal(1000, result.BuyPrice);
            Assert.Equal(2000, result.SellPrice);
            Assert.Equal(840, result.NetProfit);
            Assert.Contains("/orderbook/", handler.Requests[0].Url);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FlipperReadsSnapshotQuotesAndFiltersByProfileCaps()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-scan-{Guid.NewGuid():N}");
        try
        {
            var catalog = await CatalogAsync(Path.Combine(root, "data"));
            var handler = new StubHttpHandler(
                """[{"location":"Bridgewatch","item_id":"T4_CLOTH","quality":1,"data":[{"item_count":500,"avg_price":1200,"timestamp":"2026-12-17T00:00:00"}]}]""");
            var time = new FakeTimeSource();
            await using var store = new MarketStore(":memory:");
            var client = new AodpClient(new HttpClient(handler), store, new AodpRateLimiter(time), time);
            await store.UpsertQuotesAsync([
                new MarketQuote("europe", ItemId, "Bridgewatch", 1, 1000, Now, 900, Now,
                    Now, QuoteSource.Rest, (Now + TimeSpan.FromMinutes(10)).ToUnixTimeMilliseconds()),
                new MarketQuote("europe", ItemId, "Black Market", 1, 800, Now, 2000, Now,
                    Now, QuoteSource.Rest, (Now + TimeSpan.FromMinutes(10)).ToUnixTimeMilliseconds())
            ]);
            var scanner = new FlipScanner(store, client, catalog, time);
            var profile = new CharacterProfile { TierCaps = new Dictionary<string, int> { ["misc"] = 3 } };

            var results = await scanner.ScanAsync("europe", [ItemId], ["Bridgewatch"], ["Black Market"],
                new AccountSettings(), profile, ExitGesture.FillBuyOrder, TimeSpan.FromHours(1));

            var result = Assert.Single(results);
            Assert.False(result.IsAllowed);
            Assert.Equal("Above tier cap", result.RejectReason);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
