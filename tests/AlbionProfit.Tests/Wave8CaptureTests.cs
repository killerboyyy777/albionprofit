using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class Wave8CaptureTests
{
    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found.");
            return dir.FullName;
        }
    }

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    [Fact]
    public void RestartRegistrationStillAllowsUpgrades()
    {
        var app = Source("App.xaml.cs");
        Assert.Contains("RegisterApplicationRestart(null, 1 | 2 | 8)", app);
        Assert.DoesNotContain("1 | 2 | 4 | 8", app);
    }

    [Fact]
    public void PendingRollbackIsClearedForEachImport()
    {
        var service = Source("Journal", "JournalService.cs");
        var wrapper = service[(service.IndexOf("public Task<int> ImportCsvAsync(string path, CancellationToken", StringComparison.Ordinal))..];
        Assert.Contains("PendingRollback = null;", wrapper[..300]);
        Assert.Contains("PendingRollback = null;", service);
    }

    [Theory]
    [InlineData("5||5000|1000")]
    [InlineData("5|T4_CLOTH|-5000|1000")]
    [InlineData("5|T4_CLOTH|5000|9223372036854775807")]
    public void MailParserRejectsMalformedRows(string body)
    {
        Assert.Null(TradeEventParser.ParseMailBody(body, "Alice", "s1",
            DateTimeOffset.UtcNow, "42", "purchase"));
    }

    [Fact]
    public void LootParserRejectsPresentButInvalidQuantity()
    {
        var parameters = new Dictionary<byte, object>
        {
            [1] = "Rat", [2] = "Alice", [4] = "T4_CLOTH", [5] = "2.5"
        };
        Assert.Null(LootEventParser.Parse(parameters, "Alice", "s1", DateTimeOffset.UtcNow));
        parameters.Remove(5);
        Assert.NotNull(LootEventParser.Parse(parameters, "Alice", "s1", DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(4294967297L, 100L)]
    [InlineData(4L, -5L)]
    public void MarketOrderDecoderRejectsBadQualityAndPrices(long quality, long sell)
    {
        var parameters = new Dictionary<byte, object>
        {
            [0] = "T4_CLOTH", [1] = "Bridgewatch", [2] = quality,
            [3] = sell, [4] = 3L, [5] = 0L, [6] = 0L
        };
        Assert.False(new MarketOrderEventDecoder().TryDecode(1, parameters,
            DateTimeOffset.UtcNow, "Alice", out _));
    }

    [Fact]
    public async Task SlowDripBodyHasAnOverallDeadline()
    {
        using var http = new HttpClient(new DripHandler()) { Timeout = TimeSpan.FromMilliseconds(300) };
        await using var store = new MarketStore(":memory:");
        var clock = new FakeTimeSource();
        var client = new AodpClient(http, store, new AodpRateLimiter(clock), clock,
            totalBodyReadTimeout: TimeSpan.FromMilliseconds(600));
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync<string>("slow", ["T4_CLOTH"]));
    }

    private sealed class DripHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new DripContent()
            });
    }

    private sealed class DripContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = new byte[] { (byte)'x' };
            for (var index = 0; index < 200; index++)
            {
                await Task.Delay(50);
                await stream.WriteAsync(chunk);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 200;
            return true;
        }
    }
}
