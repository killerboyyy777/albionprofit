using AlbionProfit.App.Capture;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound7Tests
{
    [Fact]
    public async Task OverlappingStartsDisposeEachProviderExactlyOnce()
    {
        using var bus = new EventBus();
        var receiver = new CaptureReceiver(bus);
        using var host = new CaptureHost(bus, receiver);
        var first = new TrackedProvider();
        var second = new TrackedProvider();
        var created = 0;
        host.RegisterProvider(CaptureProviderKind.Npcap, () =>
            Interlocked.Increment(ref created) == 1 ? first : second);

        var startFirst = Task.Run(() => host.Start());
        await first.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var startSecond = Task.Run(() => host.Start());
        await second.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        first.Release.TrySetResult();
        await startFirst.WaitAsync(TimeSpan.FromSeconds(5));
        host.Stop();
        second.Release.TrySetResult();
        await startSecond.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
        Assert.False(host.IsRunning);
    }

    private sealed class TrackedProvider : IPacketProvider, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DisposeCount;
        public bool IsRunning { get; private set; }
        public event EventHandler? GameDataDetected;

        public async Task<CaptureStartResult> StartAsync()
        {
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            IsRunning = true;
            GameDataDetected?.Invoke(this, EventArgs.Empty);
            return CaptureStartResult.Ok(1);
        }

        CaptureStartResult IPacketProvider.Start() => StartAsync().GetAwaiter().GetResult();

        public void Stop() => IsRunning = false;

        public void Dispose()
        {
            Interlocked.Increment(ref DisposeCount);
            Stop();
        }
    }
}
