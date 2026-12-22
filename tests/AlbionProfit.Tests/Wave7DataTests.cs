using System.Net;
using System.Security.Cryptography;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Wave 7 data-layer regressions: body-read deadline, coalesced-load cleanup,
/// dataset download timeout/retry, cache prune on writes and manifest/hash agreement.
/// No test touches the network or AODP; HTTP is always stubbed locally.
/// </summary>
public sealed class Wave7DataTests
{
    private const string OnePrice =
        """[{"item_id":"T4_CLOTH","city":"Bridgewatch","quality":1,"sell_price_min":100,"sell_price_min_date":"2026-12-18T10:00:00","buy_price_max":90,"buy_price_max_date":"2026-12-18T10:00:00"}]""";

    private static string TempDir() => Path.Combine(Path.GetTempPath(), $"albionprofit-wave7-{Guid.NewGuid():N}");

    // ---- Finding 1: AodpClient body read timeout after ResponseHeadersRead -------------

    [Fact]
    public async Task StalledBodyAfterHeadersFailsWithinTheReadDeadline()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream(Encoding.UTF8.GetBytes("[")))
        });
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(200) };
        await using var cache = new MarketStore(":memory:");
        var time = new FakeTimeSource();
        var client = new AodpClient(http, cache, new AodpRateLimiter(time, 100, 300), time);

        var pending = client.GetPricesAsync(["T4_CLOTH"], new AodpQuery());
        var winner = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(pending, winner); // a stalled body must settle, not hang
        // The body deadline is internal, so the failure is categorized as transient;
        // genuine caller cancellation still propagates as OperationCanceledException.
        await Assert.ThrowsAnyAsync<AodpTransientException>(() => pending);
    }

    // ---- Finding 2: SnapshotService coalescing entry is released on a hung load --------

    [Fact]
    public async Task HungOnDemandLoadReleasesItsCoalescingKey()
    {
        var time = new FakeTimeSource();
        await using var store = new MarketStore(":memory:", time);
        var handler = new FlipFlopHandler();
        var service = new SnapshotService(
            new AodpClient(new HttpClient(handler), store, new AodpRateLimiter(time, 100, 300), time),
            store, time,
            new SnapshotOptions
            {
                Locations = ["Bridgewatch"],
                Qualities = [1],
                // This timeout governs EVERY on-demand load, including the successful
                // second one. 200 ms was too tight under load and cancelled the retry;
                // 2 s is generous for the in-memory path while the first load still hangs
                // on FlipFlopHandler until the timeout fires.
                OnDemandLoadTimeout = TimeSpan.FromSeconds(2)
            });

        var first = service.GetQuotesAsync(["T4_CLOTH"]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(1, handler.Count); // the hung load was cancelled by the on-demand timeout

        // No sleep: a settled task removes its dead coalescing key in the caller's finally.
        var inFlight = (System.Collections.IDictionary)typeof(SnapshotService)
            .GetField("_inFlight", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(service)!;
        Assert.Empty(inFlight);

        handler.StartResponding();
        var second = await service.GetQuotesAsync(["T4_CLOTH"]);
        Assert.Single(second);
        Assert.Equal(2, handler.Count); // a fresh load ran, so the dead key was removed
    }

    // ---- Finding 3: DatasetRepository download timeout + one automatic retry -----------

    [Fact]
    public async Task DownloadRetriesOnceOnTransientHttpFailure()
    {
        var calls = 0;
        var handler = new StubHttpHandler(_ => Interlocked.Increment(ref calls) == 1
            ? StubHttpHandler.Error(HttpStatusCode.InternalServerError)
            : StubHttpHandler.Json("[]"));
        var dir = TempDir();
        try
        {
            var options = new DatasetOptions
            {
                DataDirectory = dir,
                Sources = new Dictionary<string, string> { [DatasetNames.World] = "https://example.invalid/world.json" }
            };
            var repository = new DatasetRepository(new HttpClient(handler), options);

            var path = await repository.GetPathAsync(DatasetNames.World);

            Assert.True(File.Exists(path));
            Assert.Equal(2, calls);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task DownloadTimeoutBoundsAStalledBody()
    {
        var handler = new HangingHandler();
        var dir = TempDir();
        try
        {
            var options = new DatasetOptions
            {
                DataDirectory = dir,
                DownloadTimeout = TimeSpan.FromMilliseconds(150),
                Sources = new Dictionary<string, string> { [DatasetNames.World] = "https://example.invalid/world.json" }
            };
            var repository = new DatasetRepository(new HttpClient(handler), options);

            var pending = repository.GetPathAsync(DatasetNames.World);
            var winner = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(pending, winner);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(2, handler.Count); // timed out once, retried once, then threw
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task DownloadRetriesOnceOnHashMismatch()
    {
        var good = Encoding.UTF8.GetBytes("[]");
        var goodHash = Convert.ToHexString(SHA256.HashData(good)).ToLowerInvariant();
        var calls = 0;
        var handler = new StubHttpHandler(_ => Interlocked.Increment(ref calls) == 1
            ? StubHttpHandler.Json("[1]") // wrong body -> hash mismatch
            : StubHttpHandler.Json("[]")); // matches the expected hash
        var repository = new DatasetRepository(new HttpClient(handler));

        var bytes = await repository.DownloadVerifiedAsync(
            "https://example.invalid/x.json", goodHash, "x.json", CancellationToken.None);

        Assert.Equal("[]", Encoding.UTF8.GetString(bytes));
        Assert.Equal(2, calls);
    }

    // ---- Finding 9: PutAsync prunes expired market_cache rows ---------------------------

    [Fact]
    public async Task PutAsyncPrunesExpiredCacheRowsInACacheOnlySession()
    {
        var start = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeSource(start);
        await using var store = new MarketStore(":memory:", clock);

        await store.PutAsync("stale", "{}", start.AddHours(-25), TimeSpan.FromHours(1));
        Assert.NotNull(await store.GetAsync("stale"));

        clock.Advance(TimeSpan.FromHours(2));
        await store.PutAsync("fresh", "{}", clock.UtcNow, TimeSpan.FromMinutes(5));

        Assert.Null(await store.GetAsync("stale"));
        Assert.NotNull(await store.GetAsync("fresh"));
    }

    // ---- Finding 10: shipped manifest and the code agree --------------------------------

    [Fact]
    public void ManifestAndCodeHashesAgree()
    {
        var manifestPath = FindManifest();
        var fromManifest = ParseManifest(manifestPath);

        string[] names =
        [
            DatasetNames.Items, DatasetNames.World, DatasetNames.JournalItems,
            DatasetNames.Recipes, DatasetNames.CraftMeta, DatasetNames.Journals
        ];
        foreach (var name in names)
            Assert.True(fromManifest.ContainsKey(name), $"datasets.sha256 is missing {name}");

        // The baked-in fallback is a mirror of the manifest: one authoritative list.
        Assert.Equal(fromManifest.Count, DatasetOptions.BakedInHashes.Count);
        foreach (var pair in fromManifest)
            Assert.Equal(pair.Value, DatasetOptions.BakedInHashes[pair.Key]);

        // Loading from the manifest yields the same hashes, and so does the effective source.
        var dataDirectory = Path.GetDirectoryName(manifestPath)!;
        var loaded = DatasetOptions.LoadManifestHashes(dataDirectory);
        Assert.NotNull(loaded);
        Assert.Equal(fromManifest.Count, loaded.Count);
        foreach (var pair in fromManifest)
        {
            Assert.Equal(pair.Value, loaded[pair.Key]);
            Assert.Equal(pair.Value, DatasetOptions.ExpectedHashes[pair.Key]);
        }
    }

    // ---- helpers ------------------------------------------------------------------------

    private static string FindManifest()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "data", DatasetOptions.HashManifestName);
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        throw new InvalidOperationException("datasets.sha256 was not found in any parent directory.");
    }

    private static Dictionary<string, string> ParseManifest(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path))
        {
            var parts = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2) result[parts[^1]] = parts[0].ToLowerInvariant();
        }
        return result;
    }

    /// <summary>Returns one partial chunk, then blocks until the read token is cancelled.</summary>
    private sealed class StallingStream : Stream
    {
        private readonly byte[] _prefix;
        private int _position;

        public StallingStream(byte[] prefix) => _prefix = prefix;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < _prefix.Length)
            {
                var count = Math.Min(buffer.Length, _prefix.Length - _position);
                _prefix.AsSpan(_position, count).CopyTo(buffer.Span);
                _position += count;
                return count;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Hangs (honouring cancellation) until told to return a real price response.</summary>
    private sealed class FlipFlopHandler : HttpMessageHandler
    {
        private int _respond;

        public int Count { get; private set; }

        public void StartResponding() => Interlocked.Exchange(ref _respond, 1);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            if (Volatile.Read(ref _respond) == 0)
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return StubHttpHandler.Json(OnePrice);
        }
    }

    /// <summary>Always stalls until the caller's token is cancelled.</summary>
    private sealed class HangingHandler : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return StubHttpHandler.Json("[]");
        }
    }
}
