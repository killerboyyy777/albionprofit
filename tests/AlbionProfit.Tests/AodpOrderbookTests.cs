using System.Text.Json;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class AodpOrderbookTests
{
    private const string OrderbookJson =
        """[{"item_id":"T4_2H_BOW","city":"Bridgewatch","quality":1,"sell":[{"price":3900,"amount":3,"updated_at":"2026-12-17T19:09:11"},{"price":4595,"amount":1,"updated_at":"2026-12-17T19:09:11"}],"buy":[{"price":3800,"amount":12,"updated_at":"2026-12-17T19:00:00"}]},{"item_id":"T4_2H_BOW","city":"Black Market","quality":1,"sell":[],"buy":[]}]""";

    private const string HistoryJson =
        """[{"location":"Bridgewatch","item_id":"T4_CLOTH","quality":1,"data":[{"item_count":100,"avg_price":250,"timestamp":"2026-12-15T00:00:00"},{"item_count":200,"avg_price":300,"timestamp":"2026-12-16T00:00:00"}]}]""";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public void ParsesStandingOrdersAndEmptyBooks()
    {
        var books = JsonSerializer.Deserialize<List<AodpOrderbook>>(OrderbookJson, Json)!;

        Assert.Equal(2, books.Count);
        Assert.Equal("Bridgewatch", books[0].City);
        Assert.Equal(2, books[0].Sell!.Count);
        Assert.Equal(3900, books[0].Sell![0].Price);
        Assert.Equal(3, books[0].Sell![0].Amount);
        Assert.Equal("2026-12-17T19:09:11", books[0].Sell![0].UpdatedAt);
        Assert.Equal(3800, books[0].Buy![0].Price);
        Assert.Empty(books[1].Sell!);
    }

    [Fact]
    public void ParsesHistoryBlocksWithVolumeAndAveragePrice()
    {
        var blocks = JsonSerializer.Deserialize<List<AodpHistoryBlock>>(HistoryJson, Json)!;

        Assert.Single(blocks);
        Assert.Equal("Bridgewatch", blocks[0].Location);
        Assert.Equal(2, blocks[0].Data!.Count);
        Assert.Equal(200, blocks[0].Data![1].ItemCount);
        Assert.Equal(300, blocks[0].Data![1].AvgPrice);
    }

    [Fact]
    public async Task ClientReturnsTypedOrderbooksFromTheOrderbookEndpoint()
    {
        var handler = new StubHttpHandler(OrderbookJson);
        var time = new FakeTimeSource();
        await using var cache = new MarketStore(":memory:");
        var client = new AodpClient(new HttpClient(handler), cache, new AodpRateLimiter(time), time);

        var books = await client.GetOrderbooksAsync(["T4_2H_BOW"], AodpQuery.FromOptions(new AodpOptions()));

        Assert.Equal(2, books.Count);
        Assert.Contains("/api/v2/stats/orderbook/", Assert.Single(handler.Requests).Url);
        Assert.Equal(3, books[0].Sell![0].Amount);
    }
}
