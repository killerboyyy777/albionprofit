using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class SnapshotServiceTests
{
    private static string Price(string id, long sell = 1000) =>
        $"[{{\"item_id\":\"{id}\",\"city\":\"Bridgewatch\",\"quality\":1,\"sell_price_min\":{sell}," +
        $"\"sell_price_min_date\":\"2026-12-18T10:00:00\",\"buy_price_max\":{sell - 100}," +
        "\"buy_price_max_date\":\"2026-12-18T10:00:00\"}]";

    private static string FirstId(string url) => url.Split('?')[0].Split('/').Last().Split(',')[0];

    private static SnapshotService Build(
        HttpMessageHandler handler,
        FakeTimeSource time,
        MarketStore store,
        SnapshotOptions? options = null,
        AodpOptions? aodp = null) =>
        new(
            new AodpClient(new HttpClient(handler), store,
                new AodpRateLimiter(time, aodp?.RequestsPerMinute ?? 100, aodp?.RequestsPerFiveMinutes ?? 300),
                time, aodp),
            store, time, options);

    [Fact]
    public async Task BaselineBatchesStayUnderUrlCapAndObeyRateLimits()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:");
        var handler = new StubHttpHandler(request => StubHttpHandler.Json(Price(FirstId(request.RequestUri!.ToString()))));
        var aodp = new AodpOptions { MaxUrlLength = 260, RequestsPerMinute = 2, RequestsPerFiveMinutes = 100 };
        var service = Build(handler, time, store,
            new SnapshotOptions { Locations = ["Bridgewatch"], Qualities = [1] }, aodp);
        var ids = Enumerable.Range(0, 40).Select(i => $"ITEM_WITH_LONG_NAME_{i:0000}").ToArray();

        var pending = service.RefreshBaselineAsync(ids);
        Assert.True(handler.Requests.Count <= 2); // limiter holds the third batch
        await FakeTimePump.AwaitAsync(pending, time, TimeSpan.FromSeconds(30));

        var requests = handler.Requests;
        Assert.True(requests.Count > 2);
        Assert.All(requests, request => Assert.True(request.Url.Length <= aodp.MaxUrlLength));
        var seen = requests.SelectMany(request => request.Url.Split('?')[0].Split('/').Last().Split(','))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(ids.Length, seen.Count);
    }

    [Fact]
    public async Task DefaultBaselineCoversEightLocationsAndAllQualities()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:");
        var handler = new StubHttpHandler(Price("T4_CLOTH"));
        var service = Build(handler, time, store);

        await service.RefreshBaselineAsync(["T4_CLOTH"]);

        var url = Assert.Single(handler.Requests, request => request.Url.Contains("/prices/")).Url;
        Assert.Contains("Black%20Market", url);
        Assert.Contains("Thetford", url);
        Assert.Contains("qualities=1,2,3,4,5", url);
    }

    [Fact]
    public async Task LiveFreshOrderSuppressesRestFetchThenExpires()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:", time);
        var handler = new StubHttpHandler(Price("T4_CLOTH", 1000));
        var service = Build(handler, time, store,
            new SnapshotOptions { Locations = ["Bridgewatch"], Qualities = [1] });
        string[] locations = ["Bridgewatch"];
        int[] qualities = [1];

        await service.ObserveLiveOrderAsync("T4_CLOTH", "Bridgewatch", 1, 500, 400);
        var written = await service.RefreshBaselineAsync(["T4_CLOTH"]);

        Assert.Equal(0, written);
        Assert.DoesNotContain(handler.Requests, request => request.Url.Contains("/prices/"));
        var live = Assert.Single(await store.GetQuotesAsync("europe", ["T4_CLOTH"], locations, qualities));
        Assert.Equal(500, live.SellPriceMin);
        Assert.Equal(QuoteSource.Live, live.Source);

        time.Advance(TimeSpan.FromMinutes(6));
        await service.RefreshBaselineAsync(["T4_CLOTH"]);

        Assert.Single(handler.Requests, request => request.Url.Contains("/prices/"));
        var rest = Assert.Single(await store.GetQuotesAsync("europe", ["T4_CLOTH"], locations, qualities));
        Assert.Equal(1000, rest.SellPriceMin);
        Assert.Equal(QuoteSource.Rest, rest.Source);
    }

    [Fact]
    public async Task ConcurrentOnDemandReadsShareOnePipeline()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new GatedHttpHandler(gate.Task);
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:");
        var service = Build(handler, time, store);

        var first = service.GetQuotesAsync(["T4_CLOTH"]);
        var second = service.GetQuotesAsync(["T4_CLOTH"]);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        gate.SetResult(StubHttpHandler.Json(Price("T4_CLOTH")));
        var results = await Task.WhenAll(first, second);

        Assert.Equal(1, handler.Count);
        Assert.All(results, quotes => Assert.Single(quotes));
    }

    [Fact]
    public async Task SchedulesTwiceDailyBaselineAndPeriodicHotSet()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:");
        var service = Build(new StubHttpHandler("[]"), time, store);

        Assert.Equal(new DateTimeOffset(2026, 12, 18, 18, 0, 0, TimeSpan.Zero),
            service.NextBaselineUtc(new DateTimeOffset(2026, 12, 18, 7, 30, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 18, 0, 0, TimeSpan.Zero),
            service.NextBaselineUtc(new DateTimeOffset(2026, 12, 18, 13, 0, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2026, 12, 19, 6, 0, 0, TimeSpan.Zero),
            service.NextBaselineUtc(new DateTimeOffset(2026, 12, 18, 19, 0, 0, TimeSpan.Zero)));

        Assert.True(service.IsBaselineDue(new DateTimeOffset(2026, 12, 18, 19, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero)));
        Assert.False(service.IsBaselineDue(new DateTimeOffset(2026, 12, 18, 7, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero)));
        Assert.Equal(TimeSpan.FromMinutes(5), service.DelayUntil(
            new DateTimeOffset(2026, 12, 18, 7, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 18, 7, 30, 0, TimeSpan.Zero)));
    }
}
