using System.Net;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class AodpClientTests
{
    private const string OnePrice =
        """[{"item_id":"T4_CLOTH","city":"Lymhurst","quality":1,"sell_price_min":123,"sell_price_min_date":"2026-12-18T00:00:00","buy_price_max":100,"buy_price_max_date":"2026-12-18T00:00:00"}]""";

    private static AodpClient Client(StubHttpHandler handler, FakeTimeSource time, IMarketCache cache,
        AodpOptions? options = null) =>
        new(new HttpClient(handler), cache,
            new AodpRateLimiter(time, options?.RequestsPerMinute ?? 100, options?.RequestsPerFiveMinutes ?? 300),
            time, options);

    [Fact]
    public async Task BatchingSplitsIdsKeepsUrlsShortAndCoversEveryId()
    {
        var handler = new StubHttpHandler(OnePrice);
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var options = new AodpOptions { MaxUrlLength = 240 };
        var client = Client(handler, time, cache, options);
        var ids = Enumerable.Range(0, 40).Select(i => $"ITEM_WITH_LONG_NAME_{i:0000}").ToArray();

        var prices = await client.GetPricesAsync(ids, new AodpQuery());

        var requests = handler.Requests;
        Assert.True(requests.Count > 1);
        Assert.All(requests, request =>
        {
            Assert.True(request.Url.Length <= options.MaxUrlLength);
            Assert.Contains("gzip", request.AcceptEncoding ?? "", StringComparison.OrdinalIgnoreCase);
        });
        var seen = requests.SelectMany(request =>
            request.Url.Split('?')[0].Split('/').Last().Split(',')).ToArray();
        Assert.Equal(ids.Length, seen.Length);
        Assert.Equal(ids.OrderBy(id => id), seen.OrderBy(id => id));
        Assert.Equal(requests.Count, prices.Count); // the stub returns one price per batch
        Assert.All(prices, price => Assert.Equal(123, price.SellPriceMin));
    }

    [Fact]
    public async Task FreshCacheSkipsTheSecondRequest()
    {
        var handler = new StubHttpHandler(OnePrice);
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = Client(handler, time, cache);

        await client.GetPricesAsync(["T4_CLOTH"], new AodpQuery());
        await client.GetPricesAsync(["T4_CLOTH"], new AodpQuery());

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ExpiredCacheTriggersARefresh()
    {
        var handler = new StubHttpHandler(OnePrice);
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = Client(handler, time, cache, new AodpOptions { PriceCacheTtl = TimeSpan.FromMinutes(1) });

        await client.GetPricesAsync(["T4_CLOTH"], new AodpQuery());
        time.Advance(TimeSpan.FromSeconds(61));
        await client.GetPricesAsync(["T4_CLOTH"], new AodpQuery());

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task RateLimitResetIsHonouredAndTheRequestIsRetried()
    {
        var calls = 0;
        var handler = new StubHttpHandler(_ =>
            Interlocked.Increment(ref calls) == 1
                ? StubHttpHandler.RateLimited(2)
                : StubHttpHandler.Json(OnePrice));
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = Client(handler, time, cache);

        var pending = client.GetPricesAsync(["T4_CLOTH"], new AodpQuery());
        Assert.False(pending.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(2));
        var prices = await pending;

        Assert.Single(prices);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ServerErrorsAreRetriedWithBackoff()
    {
        var calls = 0;
        var handler = new StubHttpHandler(_ => Interlocked.Increment(ref calls) <= 2
            ? StubHttpHandler.Error(HttpStatusCode.InternalServerError)
            : StubHttpHandler.Json(OnePrice));
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = Client(handler, time, cache);

        var pending = client.GetPricesAsync(["T4_CLOTH"], new AodpQuery());
        for (var i = 0; i < 20 && !pending.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        Assert.Single(await pending);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task FailedRefreshFallsBackToStaleCache()
    {
        var calls = 0;
        var handler = new StubHttpHandler(_ => Interlocked.Increment(ref calls) == 1
            ? StubHttpHandler.Json(OnePrice)
            : StubHttpHandler.Error(HttpStatusCode.BadGateway));
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = Client(handler, time, cache, new AodpOptions { PriceCacheTtl = TimeSpan.FromMinutes(1) });

        await client.GetPricesAsync(["T4_CLOTH"], new AodpQuery());
        time.Advance(TimeSpan.FromMinutes(2));
        var pending = client.GetPricesAsync(["T4_CLOTH"], new AodpQuery());
        for (var i = 0; i < 30 && !pending.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        Assert.Single(await pending);
        Assert.Equal(5, calls); // first success + four failed attempts
    }

    [Fact]
    public async Task ClientErrorsAreNotRetried()
    {
        var handler = new StubHttpHandler(StubHttpHandler.Error(HttpStatusCode.BadRequest));
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = Client(handler, time, cache);

        await Assert.ThrowsAsync<AodpException>(() => client.GetPricesAsync(["T4_CLOTH"], new AodpQuery()));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task QueryEncodesLocationNamesAndBuildUrlIncludesEncodedIds()
    {
        var handler = new StubHttpHandler(OnePrice);
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = Client(handler, time, cache);

        var query = AodpQuery.FromOptions(new AodpOptions()).ToQueryString();
        Assert.Contains("Black%20Market", query);
        Assert.Contains("qualities=1,2,3,4,5", query);
        Assert.Contains("end_date=", new AodpQuery { EndDate = "2026-12-18 12:00" }.ToQueryString());

        var url = client.BuildUrl("prices", ["T4 CLOTH"], query);
        Assert.StartsWith("https://europe.albion-online-data.com/api/v2/stats/prices/T4%20CLOTH?", url);
    }

    [Fact]
    public async Task RetryDelayParsesRetryAfterAndEpochResetHeaders()
    {
        var handler = new StubHttpHandler(OnePrice);
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = Client(handler, time, cache);

        var retryAfter = StubHttpHandler.Error(HttpStatusCode.TooManyRequests);
        retryAfter.Headers.TryAddWithoutValidation("Retry-After", "7");
        Assert.Equal(TimeSpan.FromSeconds(7), client.ParseRetryDelay(retryAfter));

        var epoch = StubHttpHandler.Error(HttpStatusCode.TooManyRequests);
        epoch.Headers.TryAddWithoutValidation("X-RateLimit-Reset",
            time.UtcNow.AddSeconds(5).ToUnixTimeSeconds().ToString());
        var delay = client.ParseRetryDelay(epoch);
        Assert.NotNull(delay);
        Assert.InRange(delay.Value.TotalSeconds, 4.0, 5.0);
    }
}
