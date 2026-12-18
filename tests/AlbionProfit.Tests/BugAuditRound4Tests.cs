using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound4Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CaptureThreadStatusDoesNotBlockUiHostCalls()
    {
        using var bus = new EventBus();
        var receiver = new CaptureReceiver(bus);
        using var host = new CaptureHost(bus, receiver);
        host.RegisterProvider(CaptureProviderKind.Npcap, () => new FakePacketProvider());

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 1;
        host.StatusChanged += (_, _) =>
        {
            if (Interlocked.Exchange(ref first, 0) == 0) return;
            entered.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(5)); // stand-in for a blocking Dispatcher.Invoke
        };

        var start = Task.Run(() => host.Start());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The UI thread must still be able to enter the host while the callback waits.
        var uiCall = Task.Run(() => host.IsRunning);
        await uiCall.WaitAsync(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ApostropheBeforeFormulaCharacterSurvivesCsvRoundTrip()
    {
        const string note = "'=SUM(A1)";
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-quote-formula-{Guid.NewGuid():N}.csv");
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
    public async Task ExportHonoursTheCharacterFilterAndReportsTheRealCount()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-filtered-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            for (var index = 0; index < 3; index++)
                await history.AddStorageAsync(new StorageChange("Alice", "s1", Now.AddSeconds(index),
                    "bank", "Bridgewatch", "T4_CLOTH", 1, index + 1));
            for (var index = 0; index < 2; index++)
                await history.AddStorageAsync(new StorageChange("Bob", "s2", Now.AddSeconds(index),
                    "bank", "Lymhurst", "T4_WOOD", 1, index + 1));

            var path = Path.Combine(root, "storage.csv");
            var exported = await history.ExportStorageCsvAsync(path, character: "Alice");
            Assert.Equal(3, exported);
            Assert.Equal(4, (await File.ReadAllLinesAsync(path)).Length); // header + 3 rows
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
