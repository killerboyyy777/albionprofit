using System.Text.Json;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Services;
using AlbionProfit.App.Services.AodpUpload;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class AodpUploadTests
{
    [Fact]
    public void UploadToAodpDefaultsOn() => Assert.True(new CaptureSettings().UploadToAodp);

    [Fact]
    public async Task ToggleOffQueuesAndSendsNothing()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => false,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0));
            uploader.Observe(Order("T4_SWORD", "Martlock", 2, 0, 0, 99, 7));
            await Task.Delay(150);

            Assert.Equal(0, ingest.Calls);
            Assert.Equal(0L, uploader.DroppedCount);
            Assert.Empty(ingest.Published);
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    [Fact]
    public async Task ToggleOnSendsOnlyExpectedMarketMessages()
    {
        var ingest = new FakeIngest();
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(100), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0));
            uploader.Observe(Order("T4_SWORD", "Martlock", 2, 0, 0, 99, 7));
            await WaitFor(() => ingest.Published.Count >= 1);

            var published = Assert.Single(ingest.Published);
            Assert.Equal(AodpIngestTopics.MarketOrders, published.Topic);
            using var document = JsonDocument.Parse(published.Json);
            var orders = document.RootElement.GetProperty("Orders");
            Assert.Equal(2, orders.GetArrayLength());

            var offer = orders[0];
            Assert.Equal("T4_BOW", offer.GetProperty("ItemTypeId").GetString());
            Assert.Equal("T4_BOW", offer.GetProperty("ItemGroupTypeId").GetString());
            Assert.Equal("Bridgewatch", offer.GetProperty("LocationId").GetString());
            Assert.Equal(1, offer.GetProperty("QualityLevel").GetInt32());
            Assert.Equal(123, offer.GetProperty("UnitPriceSilver").GetInt64());
            Assert.Equal(5, offer.GetProperty("Amount").GetInt64());
            Assert.Equal("offer", offer.GetProperty("AuctionType").GetString());

            var request = orders[1];
            Assert.Equal("T4_SWORD", request.GetProperty("ItemTypeId").GetString());
            Assert.Equal("Martlock", request.GetProperty("LocationId").GetString());
            Assert.Equal(2, request.GetProperty("QualityLevel").GetInt32());
            Assert.Equal(99, request.GetProperty("UnitPriceSilver").GetInt64());
            Assert.Equal(7, request.GetProperty("Amount").GetInt64());
            Assert.Equal("request", request.GetProperty("AuctionType").GetString());

            // Strict data minimisation: no identity or unrelated captured data.
            Assert.DoesNotContain("Alice", published.Json, StringComparison.Ordinal);
            Assert.DoesNotContain("Character", published.Json, StringComparison.Ordinal);
            Assert.DoesNotContain("wallet", published.Json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("session", published.Json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("loot", published.Json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    [Fact]
    public async Task UnreachableIngesterIsNonFatalAndPumpKeepsRunning()
    {
        var ingest = new FakeIngest(failFirst: true);
        var uploader = new AodpMarketUploader(ingest, () => true,
            batchInterval: TimeSpan.FromMilliseconds(20), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0));
            await WaitFor(() => ingest.Calls >= 1);
            Assert.Empty(ingest.Published); // failed batch was dropped

            uploader.Observe(Order("T4_SWORD", "Martlock", 2, 0, 0, 99, 7));
            await WaitFor(() => ingest.Published.Count >= 1);
            Assert.Single(ingest.Published);

            uploader.Observe(Order("T4_CLOTH", "Lymhurst", 1, 50, 2, 0, 0));
            await WaitFor(() => ingest.Published.Count >= 2);
            Assert.Equal(2, ingest.Published.Count);
        }
        finally
        {
            await uploader.DisposeAsync();
        }
    }

    [Fact]
    public async Task BoundedQueueDropsWhenFull()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ingest = new FakeIngest(gate);
        var uploader = new AodpMarketUploader(ingest, () => true,
            capacity: 1, batchInterval: TimeSpan.FromMilliseconds(10), maxBatch: 100);
        try
        {
            uploader.Observe(Order("T4_BOW", "Bridgewatch", 1, 123, 5, 0, 0));
            await WaitFor(() => ingest.Calls >= 1); // pump is blocked in PublishAsync, queue empty

            uploader.Observe(Order("T4_SWORD", "Martlock", 2, 0, 0, 99, 7)); // fills the single slot
            uploader.Observe(Order("T4_CLOTH", "Lymhurst", 1, 50, 2, 0, 0)); // refused
            Assert.Equal(1L, uploader.DroppedCount);
        }
        finally
        {
            gate.TrySetResult();
            await uploader.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadToAodpPersistsAcrossReopen()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aodp-setting-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new CaptureSettingsStore(path))
                await store.SaveAsync(new CaptureSettings { UploadToAodp = false });
            await using (var store = new CaptureSettingsStore(path))
                Assert.False((await store.LoadAsync()).UploadToAodp);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MissingUploadColumnMigratesWithOnDefault()
    {
        var path = Path.Combine(Path.GetTempPath(), $"aodp-migration-{Guid.NewGuid():N}.db");
        try
        {
            // Simulate an existing install whose capture_settings predates the column.
            using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE capture_settings (
                        id INTEGER PRIMARY KEY CHECK (id = 1),
                        start_capture INTEGER NOT NULL DEFAULT 1
                    );
                    INSERT INTO capture_settings(id, start_capture) VALUES (1, 0);
                    """;
                command.ExecuteNonQuery();
            }

            await using (var store = new CaptureSettingsStore(path))
            {
                var settings = await store.LoadAsync();
                Assert.True(settings.UploadToAodp);
                Assert.False(settings.StartCapture);
                await store.SaveAsync(new CaptureSettings { StartCapture = false, UploadToAodp = false });
            }

            await using (var store = new CaptureSettingsStore(path))
                Assert.False((await store.LoadAsync()).UploadToAodp);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static MarketOrderEvent Order(string item, string city, int quality,
        long sellPrice, long sellAmount, long buyPrice, long buyAmount) =>
        new(item, city, quality, sellPrice, sellAmount, buyPrice, buyAmount,
            DateTimeOffset.UtcNow, "Alice");

    private static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        // A short real delay lets the background pump advance (Task.Yield can outrun it).
        using var timeout = new CancellationTokenSource(timeoutMs);
        while (!condition())
            await Task.Delay(10, timeout.Token).ConfigureAwait(false);
    }

    private sealed class FakeIngest : IAodpIngest
    {
        private readonly TaskCompletionSource? _gate;
        private readonly object _sync = new();
        private int _failFirst;
        private int _calls;

        public FakeIngest(TaskCompletionSource? gate = null, bool failFirst = false)
        {
            _gate = gate;
            _failFirst = failFirst ? 1 : 0;
        }

        public List<(string Topic, string Json)> Published { get; } = [];

        public int Calls => Volatile.Read(ref _calls);

        public async Task PublishAsync(string topic, string json, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            if (Interlocked.Exchange(ref _failFirst, 0) == 1)
                throw new InvalidOperationException("simulated unreachable ingester");
            if (_gate is not null)
                await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_sync)
                Published.Add((topic, json));
        }
    }
}
