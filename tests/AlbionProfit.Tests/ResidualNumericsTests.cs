using System.Net;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Targeted regressions for the residual audit findings: a weight-derived quantity that
/// overflowed to int.MinValue, and a malformed stale cache payload that escaped a transient
/// AODP failure instead of being evicted. All data comes from fakes; no network is touched.
/// </summary>
public sealed class ResidualNumericsTests
{
    // ---- Finding 1: huge carry weight must cap, not overflow to int.MinValue -------------

    [Fact]
    public void HugeCarryWeightIsCappedAtIntMaxInsteadOfOverflowingToNegative()
    {
        var route = new TransportRoute(
            From: "Bridgewatch", To: "Lymhurst", ItemId: "T4_CLOTH",
            BuyPrice: 900, SellPrice: 1100,
            WeightPerUnit: 1d, CarryWeight: 1e13, Budget: 0,
            Premium: false, PostSellOrder: false,
            TripTime: TimeSpan.FromHours(1), RiskWeight: 0);

        var result = TransportCalculator.Calculate(route);

        Assert.Equal(int.MaxValue, result.Quantity);
        Assert.True(result.Quantity > 0);
        Assert.True(result.NetProfit > 0);
    }

    // ---- Finding 2: a malformed stale payload is evicted and the transient surfaces -----

    private const string OnePrice =
        """[{"item_id":"T4_CLOTH","city":"Lymhurst","quality":1,"sell_price_min":123,"sell_price_min_date":"2026-12-18T00:00:00","buy_price_max":100,"buy_price_max_date":"2026-12-18T00:00:00"}]""";

    private static string PricesUrl(AodpClient client, AodpOptions options) =>
        client.BuildUrl("prices", ["T4_CLOTH"], AodpQuery.FromOptions(options).ToQueryString());

    [Fact]
    public async Task MalformedStaleCacheIsEvictedAndTransientFailureSurfaced()
    {
        const string malformed = "<html>truncated";
        var options = new AodpOptions { MaxRetries = 0, PriceCacheTtl = TimeSpan.FromMinutes(1) };
        var calls = 0;
        var handler = new StubHttpHandler(_ => Interlocked.Increment(ref calls) == 1
            ? StubHttpHandler.Error(HttpStatusCode.BadGateway)
            : StubHttpHandler.Json(OnePrice));
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = new AodpClient(new HttpClient(handler), cache, new AodpRateLimiter(time), time, options);
        var url = PricesUrl(client, options);

        // Seed an expired, malformed payload so the fresh-cache guard at :215 is skipped
        // and a transient fetch failure reaches the stale-cache fallback at :238.
        await cache.PutAsync(url, malformed, time.UtcNow, options.PriceCacheTtl);
        time.Advance(TimeSpan.FromMinutes(2));

        await Assert.ThrowsAsync<AodpTransientException>(() => client.GetPricesAsync(["T4_CLOTH"]));

        Assert.Null(await cache.GetAsync(url)); // the malformed stale entry was invalidated

        // A later successful fetch repopulates the cache with a valid payload.
        var prices = await client.GetPricesAsync(["T4_CLOTH"]);
        Assert.Equal(123, Assert.Single(prices).SellPriceMin);
        var repopulated = await cache.GetAsync(url);
        Assert.NotNull(repopulated);
        Assert.Equal(OnePrice, repopulated!.Payload);
        Assert.True(repopulated.ExpiresAtUtc > time.UtcNow);
        Assert.Equal(2, calls);
    }
}
