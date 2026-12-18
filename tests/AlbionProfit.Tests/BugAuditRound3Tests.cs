using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound3Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task StorageCsvExportIncludesRowsBeyondTheGridCap()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            for (var index = 0; index < EventStore.GridRowLimit + 10; index++)
                await history.AddStorageAsync(new StorageChange("Alice", "s1", Now.AddSeconds(index),
                    "bank", "Bridgewatch", $"T4_CLOTH_{index}", 1, index + 1));

            var path = Path.Combine(root, "storage.csv");
            await history.ExportStorageCsvAsync(path);
            var lines = await File.ReadAllLinesAsync(path);
            Assert.Equal(EventStore.GridRowLimit + 11, lines.Length); // header + all rows
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task StatusHandlerMayReenterTheCaptureHost()
    {
        using var bus = new EventBus();
        var receiver = new CaptureReceiver(bus);
        using var host = new CaptureHost(bus, receiver);
        host.RegisterProvider(CaptureProviderKind.Npcap, () => new FakePacketProvider());
        host.StatusChanged += (_, _) => _ = host.IsRunning; // re-enters the status lock

        var run = Task.Run(() =>
        {
            Assert.True(host.Start().Success);
            host.Stop();
        });
        await run.WaitAsync(TimeSpan.FromSeconds(5)); // throws if the callback deadlocks
    }

    [Fact]
    public async Task NoteStartingWithApostropheRoundTripsThroughCsv()
    {
        const string note = "'quoted note";
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-apostrophe-{Guid.NewGuid():N}.csv");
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
}
