using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound5Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TwoApostrophesBeforeAFormulaRoundTripThroughCsv()
    {
        const string note = "''=SUM(A1)";
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-double-quote-{Guid.NewGuid():N}.csv");
        try
        {
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                await service.AddAsync(new JournalEntryInput("trade", Now, "Alice", "s1", "T4_CLOTH", 1, 100, 0, note));
                await service.ExportCsvAsync(path, new JournalFilter());
            }
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                Assert.Equal(1, await service.ImportCsvAsync(path));
                Assert.Equal(note, Assert.Single(await service.QueryAsync(new JournalFilter())).Notes);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task StopDuringStartDoesNotThrowOrLeaveTheProviderCurrent()
    {
        using var bus = new EventBus();
        var receiver = new CaptureReceiver(bus);
        using var host = new CaptureHost(bus, receiver);
        var provider = new SlowProvider();
        host.RegisterProvider(CaptureProviderKind.Npcap, () => provider);

        var start = Task.Run(() => host.Start());
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Stop();
        provider.Release.TrySetResult();
        await start.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(host.IsRunning);
    }

    private sealed class SlowProvider : IPacketProvider, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

        public void Dispose() => Stop();
    }
}
