using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class MarketStoreTests
{
    [Fact]
    public async Task StoresPayloadAndPerKeyFreshness()
    {
        await using var store = new MarketStore(":memory:");
        var fetched = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

        await store.PutAsync("url", "[1,2]", fetched, TimeSpan.FromMinutes(5));

        var cached = await store.GetAsync("url");
        Assert.NotNull(cached);
        Assert.Equal("[1,2]", cached.Payload);
        Assert.Equal(fetched, cached.FetchedAtUtc);
        Assert.Equal(fetched + TimeSpan.FromMinutes(5), cached.ExpiresAtUtc);
        Assert.Equal(fetched, await store.GetFreshnessAsync("url"));
    }

    [Fact]
    public async Task OverwriteUpdatesPayloadAndInvalidateRemovesKey()
    {
        await using var store = new MarketStore(":memory:");
        var first = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

        await store.PutAsync("url", "old", first, TimeSpan.FromMinutes(5));
        await store.PutAsync("url", "new", first + TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        Assert.Equal("new", (await store.GetAsync("url"))!.Payload);
        Assert.Equal(first + TimeSpan.FromMinutes(1), await store.GetFreshnessAsync("url"));

        Assert.True(await store.InvalidateAsync("url"));
        Assert.Null(await store.GetAsync("url"));
        Assert.False(await store.InvalidateAsync("url"));
    }
}
