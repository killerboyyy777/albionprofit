using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class GameinfoIdentityResolverTests
{
    [Fact]
    public async Task ResolvesExactNameFromSearchResults()
    {
        const string json = """
            {"players":[
              {"Name":"Alice","Id":"abc-123","GuildName":"Guild"},
              {"Name":"Alicia","Id":"wrong"}
            ]}
            """;
        var handler = new StubHttpHandler(json);
        var resolver = new GameinfoIdentityResolver(new HttpClient(handler), "https://example.invalid/api/gameinfo");

        var identity = await resolver.ResolveAsync("Alice");

        Assert.NotNull(identity);
        Assert.Equal("abc-123", identity.Id);
        Assert.Equal("Guild", identity.GuildName);
        Assert.Null(identity.AllianceName);
        Assert.Contains("q=Alice", handler.Requests[0].Url);
        Assert.Null(await resolver.ResolveAsync("Nobody"));
    }
}
