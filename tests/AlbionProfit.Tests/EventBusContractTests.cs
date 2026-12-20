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
}
