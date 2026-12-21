using System.Net;
using System.Text.Json;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Targeted AodpClient regressions: malformed 200 bodies, body-deadline cancellation and
/// empty-id batching. Every response comes from a fake handler or a fake clock; no test
/// touches AODP or the network.
/// </summary>
public sealed class NumericsAodpTests
{
    private const string OnePrice =
        """[{"item_id":"T4_CLOTH","city":"Bridgewatch","quality":1,"sell_price_min":100,"sell_price_min_date":"2026-12-18T10:00:00","buy_price_max":90,"buy_price_max_date":"2026-12-18T10:00:00"}]""";

    private static string PricesUrl(AodpClient client, AodpOptions options) =>
        client.BuildUrl("prices", ["T4_CLOTH"], AodpQuery.FromOptions(options).ToQueryString());

    // ---- Finding 4: a malformed 200 is retried, categorized and never cached -------------

    [Fact]
    public async Task MalformedJsonIsRetriedThenThrownAsTransientAndNeverCached()
    {
        var options = new AodpOptions { MaxRetries = 1, RetryBaseDelay = TimeSpan.Zero };
        var calls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            Interlocked.Increment(ref calls);
            return StubHttpHandler.Json("<html>truncated body");
        });
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = new AodpClient(new HttpClient(handler), cache, new AodpRateLimiter(time), time, options);

        var exception = await Assert.ThrowsAsync<AodpTransientException>(
            () => client.GetPricesAsync(["T4_CLOTH"]));

        Assert.IsType<JsonException>(exception.InnerException);
        Assert.Equal(2, calls); // the normal retry path ran (first attempt + one retry)
        Assert.Null(await cache.GetAsync(PricesUrl(client, options))); // malformed body was not cached
    }

    [Fact]
    public async Task MalformedRefreshKeepsServingTheCachedPayload()
    {
        var options = new AodpOptions
        {
            MaxRetries = 1,
            RetryBaseDelay = TimeSpan.Zero,
            PriceCacheTtl = TimeSpan.FromMinutes(1)
        };
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("<html>captive portal</html>"));
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = new AodpClient(new HttpClient(handler), cache, new AodpRateLimiter(time), time, options);
        var url = PricesUrl(client, options);

        await cache.PutAsync(url, OnePrice, time.UtcNow, options.PriceCacheTtl);
        time.Advance(TimeSpan.FromMinutes(2)); // stale, so a refresh is attempted and fails

        var prices = await client.GetPricesAsync(["T4_CLOTH"]);

        var price = Assert.Single(prices);
        Assert.Equal(100, price.SellPriceMin);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(OnePrice, (await cache.GetAsync(url))!.Payload); // not overwritten by malformed JSON
    }

    // ---- Finding 5: a body-deadline cancellation is a transient AODP error ---------------

    [Fact]
    public async Task BodyDeadlineYieldsTransientExceptionWithCancellationInner()
    {
        using var http = new HttpClient(new StalledBodyHandler()) { Timeout = TimeSpan.FromSeconds(30) };
        await using var cache = new MarketStore(":memory:");
        var time = new FakeTimeSource();
        using var caller = new CancellationTokenSource();
        var client = new AodpClient(http, cache, new AodpRateLimiter(time), time,
            totalBodyReadTimeout: TimeSpan.FromMilliseconds(150));

        var pending = client.GetPricesAsync(["T4_CLOTH"], cancellationToken: caller.Token);
        var winner = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(pending, winner); // the deadline settles the task instead of hanging

        var exception = await Assert.ThrowsAsync<AodpTransientException>(() => pending);
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
        Assert.False(caller.IsCancellationRequested); // the caller never cancelled
    }

    [Fact]
    public async Task GenuineCallerCancellationIsNotTurnedIntoTransientException()
    {
        using var http = new HttpClient(new StalledBodyHandler());
        await using var cache = new MarketStore(":memory:");
        var time = new FakeTimeSource();
        using var caller = new CancellationTokenSource();
        var client = new AodpClient(http, cache, new AodpRateLimiter(time), time,
            totalBodyReadTimeout: TimeSpan.FromSeconds(30));

        var pending = client.GetPricesAsync(["T4_CLOTH"], cancellationToken: caller.Token);
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    // ---- Finding 6: empty ids mean no request except for id-less endpoints ---------------

    [Fact]
    public async Task EmptyIdsOnIdBasedEndpointsMakeNoRequest()
    {
        var handler = new StubHttpHandler(OnePrice);
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = new AodpClient(new HttpClient(handler), cache, new AodpRateLimiter(time), time);

        Assert.Empty(await client.GetPricesAsync([], new AodpQuery()));
        Assert.Empty(await client.GetOrderbooksAsync([]));
        Assert.Empty(await client.GetHistoryDataAsync([]));
        Assert.Empty(await client.GetAsync<string>("prices", []));
        Assert.Empty(handler.Requests); // no bare /stats/prices whole-dataset request
    }

    [Fact]
    public async Task IdLessGoldEndpointStillMakesOneCleanRequest()
    {
        const string body = """[{"price":9937,"timestamp":"2026-11-21T04:00:00"}]""";
        var handler = new StubHttpHandler(body);
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = new AodpClient(new HttpClient(handler), cache, new AodpRateLimiter(time), time);

        var gold = await client.GetGoldAsync();

        Assert.Equal(9937, Assert.Single(gold.Prices));
        var url = Assert.Single(handler.Requests).Url;
        Assert.EndsWith("/api/v2/stats/gold", url);
        Assert.DoesNotContain("?", url);
    }

    /// <summary>Headers arrive immediately; the body then blocks until a token is cancelled.</summary>
    private sealed class StalledBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream())
            });
    }

    private sealed class StallingStream : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
