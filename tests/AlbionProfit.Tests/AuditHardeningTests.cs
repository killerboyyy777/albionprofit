using AlbionProfit.App.Capture;
using AlbionProfit.App.Capture.PhotonPackageParser;
using AlbionProfit.App.Capture.Protocol18;
using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class AuditHardeningTests
{
    [Fact]
    public async Task EventBusDeliversInPublishOrderAndSurvivesFaultingHandler()
    {
        using var bus = new EventBus();
        var order = new List<string>();
        bus.Subscribe<string>(_ =>
        {
            order.Add("first");
            throw new InvalidOperationException("handler fault");
        });
        bus.Subscribe<string>(_ => order.Add("second"));
        bus.Subscribe<string>(async value =>
        {
            await Task.Yield();
            order.Add("third:" + value);
        });

        await bus.PublishAsync("a");
        await bus.PublishAsync("b");

        Assert.Equal(new[]
        {
            "first", "second", "third:a",
            "first", "second", "third:b"
        }, order);
    }

    [Fact]
    public void NonAdjacentFragmentOverlapIsRejectedAndCoverageIsContiguous()
    {
        var assembly = new PhotonFragmentAssembly(12, 3, 0);
        Assert.True(assembly.TryAddFragment(0, 0, new byte[] { 1, 2, 3, 4 }, 0));
        Assert.True(assembly.TryAddFragment(2, 8, new byte[] { 9, 10, 11, 12 }, 0));
        Assert.False(assembly.TryAddFragment(1, 3, new byte[] { 5, 6, 7, 8, 9 }, 0)); // overlaps both neighbours
        Assert.False(assembly.IsComplete);

        Assert.True(assembly.TryAddFragment(1, 4, new byte[] { 5, 6, 7, 8 }, 0));
        Assert.True(assembly.IsComplete);
        Assert.Equal(12, assembly.ReceivedByteCount);
    }

    [Fact]
    public void ProviderStopResetsDetectionAndDisposeReleasesBackend()
    {
        var backend = new FakeBackend();
        var provider = new BackendPacketProvider(backend, _ => { });
        var detections = 0;
        provider.GameDataDetected += (_, _) => detections++;

        provider.Start();
        provider.Stop();
        provider.Start();
        Assert.Equal(2, detections);

        provider.Dispose();
        Assert.True(backend.Disposed);
    }

    [Fact]
    public void CaptureHostDisposesItsProviderOnStop()
    {
        var backend = new FakeBackend();
        var provider = new BackendPacketProvider(backend, _ => { });
        using var bus = new EventBus();
        var receiver = new CaptureReceiver(bus);
        using var host = new CaptureHost(bus, receiver);
        host.RegisterProvider(CaptureProviderKind.Npcap, () => provider);

        Assert.True(host.Start().Success);
        host.Stop();

        Assert.True(backend.Disposed);
        Assert.False(host.IsRunning);
    }

    [Fact]
    public async Task JournalCsvRoundTripsQuotedNewlinesAndDedupesOnReimport()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-csv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        const string note = "line one\nline two, with a comma";
        try
        {
            var sourceDb = Path.Combine(root, "source.db");
            await using (var store = new JournalStore(sourceDb))
            {
                var service = new JournalService(store);
                await service.AddAsync(new JournalEntryInput("trade", new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero),
                    "Alice", "s1", "T4_CLOTH", 2, 500, 0, note));
                await service.ExportCsvAsync(Path.Combine(root, "journal.csv"), new JournalFilter());
            }

            await using (var store = new JournalStore(Path.Combine(root, "target.db")))
            {
                var service = new JournalService(store);
                var csv = Path.Combine(root, "journal.csv");
                Assert.Equal(1, await service.ImportCsvAsync(csv));
                Assert.Equal(0, await service.ImportCsvAsync(csv)); // stable group id dedupes

                var row = Assert.Single(await service.QueryAsync(new JournalFilter()));
                Assert.Equal(note, row.Notes);
                Assert.Equal(2, row.Quantity);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task JournalPeriodTotalsKeepBothBasesAfterRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-totals-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new JournalStore(path))
            {
                await store.AddDetailedAsync(new JournalEntryInput("trade",
                    new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero),
                    "Alice", "s1", "T4_CLOTH", 1, 100, 250, "both bases"));
            }

            // Reopening rebuilds the period buckets from rows; neither basis may be lost.
            await using (var reopened = new JournalStore(path))
            {
                var summary = await reopened.GetSummaryAsync(JournalPeriod.All);
                Assert.Equal(100, summary.RealizedProfit);
                Assert.Equal(250, summary.ProjectedProfit);
                Assert.Equal(2, summary.Entries);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void HugeLengthPrefixIsRejectedBeforeAnyAllocation()
    {
        // Protocol18 type 7 (string) with a 0xFFFFFFFF length prefix and no body.
        byte[] payload = [7, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F];
        Assert.Throws<InvalidDataException>(() => Protocol18Deserializer.Deserialize(payload));
    }

    [Fact]
    public void LengthPrefixBeyondRemainingBytesIsRejected()
    {
        // Declares 1000 bytes but supplies one.
        byte[] payload = [7, 0xE8, 0x07];
        Assert.Throws<InvalidDataException>(() => Protocol18Deserializer.Deserialize(payload));
    }

    [Fact]
    public void CompressedIntegersWithSurvivingContinuationBitThrow()
    {
        byte[] int32 = [9, .. Enumerable.Repeat((byte) 0xFF, 5)];
        byte[] int64 = [10, .. Enumerable.Repeat((byte) 0xFF, 10)];
        Assert.Throws<InvalidDataException>(() => Protocol18Deserializer.Deserialize(int32));
        Assert.Throws<InvalidDataException>(() => Protocol18Deserializer.Deserialize(int64));
    }

    [Fact]
    public void StreamValidatesPositionSeekAndWriteRanges()
    {
        var stream = new Protocol18Stream(4);
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Position = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Seek(-1, SeekOrigin.Begin));
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.SetLength(-1));

        Assert.Equal(8, stream.Seek(8, SeekOrigin.Begin)); // past-end seek is valid Stream behaviour
        stream.Write([1, 2, 3, 4], 0, 4);
        Assert.Equal(12, stream.Length);
        Assert.Equal(12, stream.Position);
    }

    private sealed class FakeBackend : ICaptureBackend
    {
        public bool Disposed { get; private set; }

        public CaptureStartResult Start(Action<byte[]> onPayload) => CaptureStartResult.Ok(1);

        public void Stop() { }

        public void Dispose() => Disposed = true;
    }
}
