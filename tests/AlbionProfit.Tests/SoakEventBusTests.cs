using AlbionProfit.App.Capture;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Soak-path coverage for the two EventBus lanes: a saturated bulk queue must not lose
/// character switches, bulk refusals stay counted and throttled, and the shell shows the
/// count. Blocking handlers are always released in a finally so a failed assertion cannot
/// leave the single-consumer pump stuck during async disposal.
/// </summary>
public sealed class SoakEventBusTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ControlEventDrainsBeforeBulkOnSaturatedBus()
    {
        await using var bus = new EventBus(1);
        using var release = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var controlName = "";

        bus.Subscribe<int>(id =>
        {
            lock (order) order.Add(id == 0 ? "bulk-blocker" : "bulk-filler");
            if (id == 0)
            {
                entered.TrySetResult();
                release.Wait();
            }
        });
        bus.Subscribe<CharacterDetectedEvent>(domainEvent =>
        {
            lock (order) order.Add("control");
            controlName = domainEvent.Name;
        });

        var blocker = Task.CompletedTask;
        var filler = Task.CompletedTask;
        var control = Task.CompletedTask;
        try
        {
            blocker = bus.PublishAsync(0);
            await entered.Task.WaitAsync(Timeout);

            // The only bulk slot is now occupied while the pump is stuck in the blocker.
            filler = bus.PublishAsync(1);
            Assert.Equal(2, bus.PublishedCount);

            control = bus.PublishAsync(
                new CharacterDetectedEvent("Hero", "hero-id", "Guild", "Europe", DateTimeOffset.UtcNow));
            Assert.Equal(3, bus.PublishedCount);
            Assert.Equal(0, bus.DroppedCount);
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(blocker, filler, control).WaitAsync(Timeout);
        Assert.Equal("Hero", controlName);
        Assert.Equal(0, bus.DroppedCount);
        Assert.Equal(new[] { "bulk-blocker", "control", "bulk-filler" }, order);
    }

    [Fact]
    public async Task ControlEventIsDeliveredWhileBulkQueueIsDropping()
    {
        await using var bulk = new EventBus(1);
        using var release = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controlRuns = 0;

        bulk.Subscribe<int>(_ =>
        {
            entered.TrySetResult();
            release.Wait();
        });
        bulk.Subscribe<CharacterDetectedEvent>(_ => Interlocked.Increment(ref controlRuns));

        var blocker = Task.CompletedTask;
        var control = Task.CompletedTask;
        long beforeControl = 0;
        try
        {
            blocker = bulk.PublishAsync(0);
            await entered.Task.WaitAsync(Timeout);

            // Index 1 takes the only free slot; indices 2..10 are refused bulk deliveries.
            for (var index = 1; index <= 10; index++) _ = bulk.PublishAsync(index);
            beforeControl = bulk.DroppedCount;
            Assert.True(beforeControl > 0);

            control = bulk.PublishAsync(
                new CharacterDetectedEvent("Hero", null, null, "Europe", DateTimeOffset.UtcNow));
            Assert.Equal(beforeControl, bulk.DroppedCount);
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(blocker, control).WaitAsync(Timeout);
        Assert.Equal(1, controlRuns);
        Assert.Equal(beforeControl, bulk.DroppedCount);
    }

    [Fact]
    public async Task DisposedBulkDropsAreCountedAndWarnedOnlyOnce()
    {
        var bus = new EventBus(8);
        bus.Subscribe<int>(_ => { });
        await bus.DisposeAsync();

        for (var index = 0; index < 50; index++) await bus.PublishAsync(index);

        Assert.Equal(50, bus.DroppedCount);
        Assert.Equal(0, bus.PublishedCount);
        Assert.Equal(1, bus.DropWarningCount);
        Assert.Contains("DroppedCount=", bus.LastDropWarningMessage ?? "");
    }

    [Fact]
    public async Task SaturatedBulkDropsAreCountedAndWarningsStayThrottled()
    {
        await using var bus = new EventBus(1);
        using var release = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bus.Subscribe<int>(_ =>
        {
            entered.TrySetResult();
            release.Wait();
        });

        var blocker = Task.CompletedTask;
        try
        {
            blocker = bus.PublishAsync(0);
            await entered.Task.WaitAsync(Timeout);

            // Index 1 takes the only free slot; indices 2..25 are refused.
            for (var index = 1; index <= 25; index++) _ = bus.PublishAsync(index);

            Assert.Equal(24, bus.DroppedCount);
            Assert.Equal(1, bus.DropWarningCount);
        }
        finally
        {
            release.Set();
        }

        await blocker.WaitAsync(Timeout);
    }

    [Fact]
    public void ViewModelStatusKeepsBaseWordingWhenNothingDropped()
    {
        var shell = new MainWindowViewModel(connectServices: false);
        shell.UseDroppedCountSource(() => 0);

        shell.ApplyCaptureStatus(new CaptureStatusEvent(true, "Europe", "Hero", true, "test"));

        Assert.Equal(0, shell.DroppedCount);
        Assert.Equal("Capture live", shell.CaptureStatusText);
    }

    [Fact]
    public async Task ViewModelStatusSurfacesLiveDroppedCount()
    {
        var bus = new EventBus(8);
        bus.Subscribe<int>(_ => { });
        await bus.DisposeAsync();
        for (var index = 0; index < 12; index++) await bus.PublishAsync(index);
        Assert.Equal(12, bus.DroppedCount);

        var shell = new MainWindowViewModel(connectServices: false);
        shell.UseDroppedCountSource(() => bus.DroppedCount);

        shell.ApplyCaptureStatus(new CaptureStatusEvent(true, "Europe", "Hero", true, "test"));

        Assert.Equal(12, shell.DroppedCount);
        Assert.Contains("Capture live", shell.CaptureStatusText);
        Assert.Contains("12 dropped", shell.CaptureStatusText);
    }
}
