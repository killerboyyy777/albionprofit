using AlbionProfit.App.Capture;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class CapturePipelineTests
{
    [Fact]
    public async Task CharacterEventAutoSwitchesTheActiveSession()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            await profiles.SetActiveAsync("Alice");
            var state = await profiles.LoadStateAsync();
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var viewModel = new ProfileViewModel(profiles, state);
            var refreshes = 0;
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => refreshes++);
            await tracker.StartWithCharacterAsync("Alice");

            var bus = new EventBus();
            var handler = new CharacterDetectionHandler(tracker);
            bus.Subscribe<CharacterDetectedEvent>(domainEvent => _ = handler.HandleAsync(domainEvent));

            await bus.PublishAsync(new CharacterDetectedEvent("Bob", "bob-id", "Guild", "europe", DateTimeOffset.UtcNow));

            Assert.Equal("Bob", tracker.CurrentCharacter);
            Assert.Equal("Bob", (await profiles.LoadStateAsync()).Active?.Name);
            Assert.Equal("Bob", viewModel.ActiveCharacter?.Name);
            Assert.True(refreshes > 0);
            Assert.NotNull(await journal.GetOpenSessionAsync("Bob"));
            Assert.Null(await journal.GetOpenSessionAsync("Alice"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task MarketOrderEventMarksTheKeyFreshAndSkipsRest()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:");
        var handlerStub = new StubHttpHandler(
            """[{"item_id":"T4_CLOTH","city":"Bridgewatch","quality":1,"sell_price_min":9999,"sell_price_min_date":"","buy_price_max":9999,"buy_price_max_date":""}]""");
        var client = new AodpClient(new HttpClient(handlerStub), store, new AodpRateLimiter(time), time);
        var snapshots = new SnapshotService(client, store, time,
            new SnapshotOptions { Locations = ["Bridgewatch"], Qualities = [1] });

        var bus = new EventBus();
        var handler = new MarketOrderHandler(snapshots);
        bus.Subscribe<MarketOrderEvent>(domainEvent => _ = handler.HandleAsync(domainEvent));
        var observed = new DateTimeOffset(2026, 12, 18, 11, 0, 0, TimeSpan.Zero);
        await bus.PublishAsync(new MarketOrderEvent("T4_CLOTH", "Bridgewatch", 1, 500, 3, 700, 4,
            observed, "Alice"));

        var quotes = await store.GetQuotesAsync("europe", ["T4_CLOTH"], ["Bridgewatch"], [1]);
        var quote = Assert.Single(quotes);
        Assert.Equal(QuoteSource.Live, quote.Source);
        Assert.Equal(500, quote.SellPriceMin);
        Assert.Equal(700, quote.BuyPriceMax);
        Assert.Equal("Alice", quote.CharacterName);
        Assert.Contains(MarketQuote.KeyFor("T4_CLOTH", "Bridgewatch", 1),
            await store.GetFreshKeysAsync("europe", time.UtcNow.ToUnixTimeMilliseconds()));

        await snapshots.RefreshBaselineAsync(["T4_CLOTH"]);
        Assert.DoesNotContain(handlerStub.Requests, request => request.Url.Contains("/prices/"));
    }

    [Fact]
    public void CaptureHostStartsAndStopsWithStatusEvents()
    {
        var bus = new EventBus();
        var receiver = new CaptureReceiver(bus);
        using var host = new CaptureHost(bus, receiver);
        var statuses = new List<CaptureStatusEvent>();
        host.StatusChanged += (_, status) => statuses.Add(status);
        host.RegisterProvider(CaptureProviderKind.Npcap, () => new FakePacketProvider());

        host.SelectedProvider = CaptureProviderKind.Npcap;
        var started = host.Start();

        Assert.True(started.Success);
        Assert.True(host.IsRunning);
        Assert.Contains(statuses, status => status.GameDataDetected && status.IsRunning);

        host.Stop();
        Assert.False(host.IsRunning);
        Assert.Contains(statuses, status => !status.IsRunning);
    }

    [Fact]
    public void MarketOrderDecoderReadsTheDocumentedSyntheticLayout()
    {
        var decoder = new MarketOrderEventDecoder
        {
            OperationCode = 66
        };
        var parameters = new Dictionary<byte, object>
        {
            [0] = "T4_CLOTH", [1] = "Bridgewatch", [2] = 1,
            [3] = 500L, [4] = 3L, [5] = 700L, [6] = 4L
        };
        var at = new DateTimeOffset(2026, 12, 18, 11, 0, 0, TimeSpan.Zero);

        Assert.True(decoder.TryDecode(66, parameters, at, "Alice", out var order));
        Assert.Equal("T4_CLOTH", order.ItemId);
        Assert.Equal(500, order.SellPrice);
        Assert.Equal(4, order.BuyAmount);
        Assert.Equal("Alice", order.Character);
        Assert.False(decoder.TryDecode(67, parameters, at, "Alice", out _));
    }
}
