using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class DeferredClosureTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task StoreReadsReturnCleanedAsksUsingStoredNormals()
    {
        await using var store = new MarketStore(":memory:");
        await store.SetNormalsAsync("europe", [new MarketNormal("europe", "T4_CLOTH", 1, 1000, 500, Now)]);
        await store.UpsertQuotesAsync([new MarketQuote("europe", "T4_CLOTH", "Bridgewatch", 1,
            2000, Now, 2000, Now, Now, QuoteSource.Rest, (Now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds())]);

        var quote = Assert.Single(await store.GetQuotesAsync("europe", ["T4_CLOTH"], ["Bridgewatch"], [1]));

        Assert.Equal(1400, quote.SellPriceMin); // 1.4x cap
        Assert.Equal(1400, quote.BuyPriceMax);
    }

    [Fact]
    public async Task SnapshotPipelineStoresMonthlyNormal()
    {
        const string history = """[{"location":"Bridgewatch","item_id":"T4_CLOTH","quality":1,"data":[{"item_count":100,"avg_price":100,"timestamp":"2026-12-14T00:00:00"},{"item_count":100,"avg_price":100,"timestamp":"2026-12-15T00:00:00"},{"item_count":100,"avg_price":100,"timestamp":"2026-12-16T00:00:00"},{"item_count":100,"avg_price":100,"timestamp":"2026-12-17T00:00:00"},{"item_count":100,"avg_price":100,"timestamp":"2026-12-18T00:00:00"}]},{"location":"Lymhurst","item_id":"T4_CLOTH","quality":1,"data":[{"item_count":100,"avg_price":120,"timestamp":"2026-12-14T00:00:00"},{"item_count":100,"avg_price":120,"timestamp":"2026-12-15T00:00:00"},{"item_count":100,"avg_price":120,"timestamp":"2026-12-16T00:00:00"},{"item_count":100,"avg_price":120,"timestamp":"2026-12-17T00:00:00"},{"item_count":100,"avg_price":120,"timestamp":"2026-12-18T00:00:00"}]},{"location":"Martlock","item_id":"T4_CLOTH","quality":1,"data":[{"item_count":100,"avg_price":100,"timestamp":"2026-12-14T00:00:00"},{"item_count":100,"avg_price":100,"timestamp":"2026-12-15T00:00:00"},{"item_count":100,"avg_price":100,"timestamp":"2026-12-16T00:00:00"},{"item_count":100,"avg_price":100,"timestamp":"2026-12-17T00:00:00"},{"item_count":100,"avg_price":100,"timestamp":"2026-12-18T00:00:00"}]}]""";
        var handler = new StubHttpHandler(history);
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:");
        var client = new AodpClient(new HttpClient(handler), store, new AodpRateLimiter(time), time);
        var snapshots = new SnapshotService(client, store, time);

        var count = await snapshots.RefreshNormalsAsync(["T4_CLOTH"]);
        var normal = (await store.GetNormalsAsync("europe")).Values.Single();

        Assert.Equal(1, count);
        Assert.Equal(100, normal.Normal); // median of the 3 daily medians
        Assert.Equal(500, normal.Volume7d); // 3 cities × 100/day × 5 days / 7
    }

    [Fact]
    public void QualityExpectedValueUsesDistributionAndSpecRolls()
    {
        var prices = new long[] { 100, 200, 400, 800, 1600 };
        var baseValue = QualityValue.Expected(prices, 0);
        var trained = QualityValue.Expected(prices, 20_000);

        var manual = QualityValue.Distribution.Zip(prices, (weight, price) => weight * price).Sum();
        Assert.Equal(manual, baseValue, 6);
        Assert.True(trained > baseValue);
        Assert.Equal(0, QualityValue.Expected(new long[] { 0, 0, 0, 0, 0 }, 0));
        Assert.Equal(100, QualityValue.Expected(new long[] { 100, 0, 0, 0, 0 }, 0), 6);
    }

    [Fact]
    public void StabilityReplayNeedsFiveDaysAndCountsProfitableDays()
    {
        var days = Enumerable.Range(0, 21)
            .Select(index => new PriceDay(Now.AddDays(-index), 100, index % 2 == 0 ? 200 : 90))
            .ToArray();
        var result = StabilityReplay.Replay(100, 200, 0.08, days);

        Assert.Equal(21, result.Days);
        Assert.Equal(11, result.ProfitableDays);
        Assert.Equal(11d / 21d, result.HitRate, 6);
        Assert.Equal(0, StabilityReplay.Replay(100, 200, 0.08, days.Take(4).ToArray()).Days);
    }

    [Fact]
    public void BestChannelPicksTheHigherNetExit()
    {
        var bm = BestChannel.Pick(100, 400, 320, 0.08);
        var city = BestChannel.Pick(100, 200, 600, 0.08);

        Assert.Equal("Black Market", bm.Name);
        Assert.Equal(268, bm.NetProfit, 6); // 400 * 0.92 - 100
        Assert.Equal("Best city", city.Name);
        Assert.Equal(437, city.NetProfit, 6); // 600 * (0.92 - 0.025) - 100
    }
}


