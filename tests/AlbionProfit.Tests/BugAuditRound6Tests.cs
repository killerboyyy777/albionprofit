using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound6Tests
{
    [Fact]
    public async Task JournalCsvRoundTripsMillisecondPrecision()
    {
        var at = new DateTimeOffset(2026, 12, 19, 12, 34, 56, TimeSpan.Zero).AddMilliseconds(789);
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-ms-{Guid.NewGuid():N}.csv");
        try
        {
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                await service.AddAsync(new JournalEntryInput("trade", at, "Alice", "s1", "T4_CLOTH", 1, 100, 0, "ms"));
                await service.ExportCsvAsync(path, new JournalFilter());
            }
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                Assert.Equal(1, await service.ImportCsvAsync(path));
                Assert.Equal(at, Assert.Single(await service.QueryAsync(new JournalFilter())).Timestamp);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ConcurrentStopLeavesProviderStoppedAndFinalStatusStopped()
    {
        using var bus = new EventBus();
        var receiver = new CaptureReceiver(bus);
        using var host = new CaptureHost(bus, receiver);
        var provider = new TrackedSlowProvider();
        host.RegisterProvider(CaptureProviderKind.Npcap, () => provider);
        var statuses = new List<CaptureStatusEvent>();
        host.StatusChanged += (_, status) => statuses.Add(status);

        var start = Task.Run(() => host.Start());
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Stop();
        provider.Release.TrySetResult();
        await start.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(provider.StopCount >= 1);
        Assert.True(provider.Disposed);
        Assert.False(host.IsRunning);
        Assert.False(statuses[^1].IsRunning);
    }

    private sealed class TrackedSlowProvider : IPacketProvider, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StopCount;
        public bool Disposed;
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

        public void Stop()
        {
            StopCount++;
            IsRunning = false;
        }

        public void Dispose()
        {
            Disposed = true;
            Stop();
        }
    }
}
