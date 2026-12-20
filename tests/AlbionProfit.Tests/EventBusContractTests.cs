using AlbionProfit.App.Capture;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class EventBusContractTests
{
    [Fact]
    public async Task AcceptedEventCountsOnceAndRunsEveryHandler()
    {
        await using var bus = new EventBus(8);
        var runs = 0;
        bus.Subscribe<string>(_ => Interlocked.Increment(ref runs));
        bus.Subscribe<string>(_ => Interlocked.Increment(ref runs));

        await bus.PublishAsync("event");

        Assert.Equal(2, runs);
        Assert.Equal(1, bus.PublishedCount);
        Assert.Equal(0, bus.DroppedCount);
    }

    [Fact]
    public async Task FullyRefusedEventCompletesWithoutRunningHandlersAndCountsOnce()
    {
        var bus = new EventBus(8);
        var runs = 0;
        bus.Subscribe<int>(_ => Interlocked.Increment(ref runs));
        bus.Subscribe<int>(_ => Interlocked.Increment(ref runs));
        await bus.DisposeAsync(); // every TryWrite now fails

        await bus.PublishAsync(42);

        Assert.Equal(0, runs);
        Assert.Equal(0, bus.PublishedCount);
        Assert.Equal(1, bus.DroppedCount);
    }

    [Fact]
    public async Task AwaitedPublishNeverExposesStaleCounters()
    {
        await using var bus = new EventBus(64);
        bus.Subscribe<int>(_ => { });
        for (var index = 0; index < 2000; index++)
        {
            var before = bus.PublishedCount;
            await bus.PublishAsync(index);
            Assert.Equal(before + 1, bus.PublishedCount);
            Assert.Equal(0, bus.DroppedCount);
        }
    }

    [Fact]
    public async Task FullyRefusedPublishesAlwaysExposeTheDroppedCount()
    {
        var bus = new EventBus(8);
        bus.Subscribe<int>(_ => { });
        await bus.DisposeAsync();
        for (var index = 0; index < 2000; index++)
        {
            var before = bus.DroppedCount;
            await bus.PublishAsync(index);
            Assert.Equal(before + 1, bus.DroppedCount);
            Assert.Equal(0, bus.PublishedCount);
        }
    }
}
