using System.Text.Json;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound17Tests
{
    [Fact]
    public async Task MalformedResponseBodyIsNotCachedAndIsRefetched()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:");
        var handler = new StubHttpHandler(
            StubHttpHandler.Json("<html>captive portal</html>"),
            StubHttpHandler.Json("[{\"item_id\":\"T4_CLOTH\",\"city\":\"Bridgewatch\",\"quality\":1," +
            "\"sell_price_min\":1000,\"sell_price_min_date\":\"2026-12-19T10:00:00\"," +
            "\"buy_price_max\":900,\"buy_price_max_date\":\"2026-12-19T10:00:00\"}]"));
        var client = new AodpClient(new HttpClient(handler), store, new AodpRateLimiter(time), time);

        await Assert.ThrowsAsync<JsonException>(() => client.GetPricesAsync(["T4_CLOTH"]));
        var prices = await client.GetPricesAsync(["T4_CLOTH"]);

        Assert.Single(prices);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ServerEditIsNormalizedAndInvalidValuesAreRejected()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-server-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new ProfileStore(Path.Combine(root, "profile.db"));
            await store.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            var state = await store.LoadStateAsync();
            var viewModel = new ProfileViewModel(store, state);

            viewModel.Server = "Europe";
            Assert.Equal("europe", viewModel.Server);
            Assert.Equal("europe", state.Account.Server);

            viewModel.Server = "attacker.example/";
            Assert.Equal("europe", viewModel.Server);
            Assert.Contains("host label", viewModel.StatusMessage);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
