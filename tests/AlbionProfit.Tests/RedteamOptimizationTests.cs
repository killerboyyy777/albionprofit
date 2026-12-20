using System.Globalization;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Capture.Protocol18;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class RedteamOptimizationTests
{
    [Fact]
    public async Task BoundedEventBusDropsNewestEventsAndCountsThem()
    {
        using var bus = new EventBus(2);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.Subscribe<int>(async _ => await gate.Task.ConfigureAwait(false));

        var publishes = Enumerable.Range(0, 6).Select(index => bus.PublishAsync(index)).ToArray();
        await Task.Delay(30); // let the first handler block and the queue fill
        gate.SetResult();
        await Task.WhenAll(publishes);

        Assert.True(bus.DroppedCount > 0);
        // Counters are per event, not per handler delivery: every publish is counted
        // exactly once, as accepted or as dropped.
        Assert.Equal(6, bus.PublishedCount + bus.DroppedCount);
    }

    [Fact]
    public async Task CsvExportNeutralisesFormulaInjection()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-csv-injection-{Guid.NewGuid():N}.csv");
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            await service.AddAsync(new JournalEntryInput("trade", DateTimeOffset.UtcNow, "=HYPERLINK(\"x\")", "s1",
                "T4_CLOTH", 1, 100, 0, "+CMD|'/c calc'!A1"));
            await service.ExportCsvAsync(path, new JournalFilter());

            var csv = File.ReadAllText(path);
            Assert.Contains("\"'=HYPERLINK(\"\"x\"\")\"", csv);
            Assert.Contains("\"'+CMD|'/c calc'!A1\"", csv);
            Assert.DoesNotContain("=HYPERLINK(\"x\"),", csv);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task JournalBucketDeltasFollowUpdatesAndDeletes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-delta-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new JournalStore(path);
            var service = new JournalService(store);
            var at = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
            await service.AddAsync(new JournalEntryInput("trade", at, "Alice", "s1", "T4_CLOTH", 1, 100, 40, "first"));
            var row = Assert.Single(await store.QueryDetailedAsync());

            await service.UpdateAsync(row.Id, new JournalEntryInput("trade", at, "Alice", "s1", "T4_CLOTH", 1, 300, 40, "updated", row.GroupId));
            var summary = await store.GetSummaryAsync(JournalPeriod.All);
            Assert.Equal(300, summary.RealizedProfit);
            Assert.Equal(40, summary.ProjectedProfit);
            Assert.Equal(2, summary.Entries);

            await service.DeleteAsync(row.GroupId!);
            summary = await store.GetSummaryAsync(JournalPeriod.All);
            Assert.Equal(0, summary.RealizedProfit);
            Assert.Equal(0, summary.ProjectedProfit);
            Assert.Equal(0, summary.Entries);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ServerNameCannotRedirectTheAodpHost()
    {
        var options = new AodpOptions { Server = "attacker.example/" };
        Assert.Equal("europe", options.Server);
        Assert.Equal("https://europe.albion-online-data.com", options.BaseUrl);
        Assert.True(AodpOptions.IsValidServer("Asia"));
        Assert.False(AodpOptions.IsValidServer("a/b"));
    }

    [Fact]
    public void DeeplyNestedAndWidePacketPrefixesAreRejected()
    {
        // 33 nested object arrays: beyond the depth cap, with no stack overflow.
        var nested = Enumerable.Repeat(new byte[] { 23, 1 }, 33).SelectMany(bytes => bytes)
            .Append((byte) 8).ToArray();
        Assert.Throws<InvalidDataException>(() => Protocol18Deserializer.Deserialize(nested));

        byte[] wide = [23, 0x80, 0x80, 0x04]; // 65536+ elements
        Assert.Throws<InvalidDataException>(() => Protocol18Deserializer.Deserialize(wide));
    }

    [Fact]
    public async Task RetryAfterIsClampedToTheConfiguredMaximum()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:");
        var client = new AodpClient(new HttpClient(new StubHttpHandler("[]")), store,
            new AodpRateLimiter(time), time, new AodpOptions { MaxRetryPause = TimeSpan.FromSeconds(60) });
        using var response = new HttpResponseMessage();
        response.Headers.TryAddWithoutValidation("Retry-After", "999999999");

        var delay = client.ParseRetryDelay(response);
        Assert.NotNull(delay);
        Assert.Equal(TimeSpan.FromSeconds(60), delay.Value);
    }
}
