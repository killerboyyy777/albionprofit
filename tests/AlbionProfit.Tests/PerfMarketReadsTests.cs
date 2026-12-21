using System.Collections.Concurrent;
using AlbionProfit.App.Data;
using Xunit;

// Blocking GetResult is intentional here: keeping the caller thread occupied is what
// forces Task.Run to execute the read on a different (worker) thread.
#pragma warning disable xUnit1031

namespace AlbionProfit.Tests;

/// <summary>
/// Perf regression for minor 10. Baseline: reading 20k quotes back completed mostly
/// synchronously on the UI thread because Microsoft.Data.Sqlite's async APIs finish
/// inline (0.31-0.37 s blocking the dispatcher).
///
/// Before: GetQuotesAsync - ~0.31-0.37 s on the caller/UI thread.
/// After:  GetQuotesAsync - the full read/clean runs on a thread-pool worker; the
///         caller is free as soon as the work is queued.
///
/// Wall-clock assertions are deliberately omitted (CI jitter); the deterministic
/// worker-thread and identical-result assertions below guard the fix instead.
/// </summary>
public sealed class PerfMarketReadsTests
{
    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found.");
            return dir.FullName;
        }
    }

    [Fact]
    public void QuoteReadRunsOnWorkerThreadAndReturnsIdenticalQuotes()
    {
        const int count = 2_000;
        var callerThread = Environment.CurrentManagedThreadId;
        var clock = new ThreadRecordingTimeSource();
        var store = new MarketStore(":memory:", clock);

        try
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var itemIds = Enumerable.Range(0, count).Select(i => $"T4_ITEM{i:D5}").ToArray();
            store.UpsertQuotesAsync(itemIds.Select((id, i) => new MarketQuote(
                "europe", id, "Bridgewatch", 1, 100 + i, now, 200 + i, now, now,
                QuoteSource.Rest, now.AddHours(1).ToUnixTimeMilliseconds(), "perf")))
                .GetAwaiter().GetResult();

            // Drop thread ids recorded by construction and the write above. The only
            // remaining UtcNow access is inside the offloaded quote read (var now = ...).
            clock.Reset();

            // Blocking GetResult keeps the caller thread occupied so Task.Run cannot reuse
            // it for the queued read. The recorded UtcNow access must therefore come from
            // a different (worker) thread.
            var first = store.GetQuotesAsync("europe", itemIds, ["Bridgewatch"], [1]).GetAwaiter().GetResult();
            var second = store.GetQuotesAsync("europe", itemIds, ["Bridgewatch"], [1]).GetAwaiter().GetResult();

            Assert.Equal(count, first.Count);
            Assert.Equal(first, second);
            Assert.Equal(100, first[0].SellPriceMin);
            Assert.Equal(200, first[0].BuyPriceMax);
            Assert.Equal("perf", first[0].CharacterName);

            Assert.NotEmpty(clock.Threads);
            Assert.DoesNotContain(callerThread, clock.Threads);
        }
        finally
        {
            store.DisposeAsync().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void QuoteReadSourceOffloadsThroughTaskRun()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot,
            "src/AlbionProfit.App/Data/MarketStore.cs"));
        var start = source.IndexOf("public Task<IReadOnlyList<MarketQuote>> GetQuotesAsync(",
            StringComparison.Ordinal);
        Assert.True(start >= 0, "GetQuotesAsync signature not found.");
        var end = source.IndexOf("private async Task<IReadOnlyList<MarketQuote>> GetQuotesCoreAsync(",
            StringComparison.Ordinal);
        Assert.True(end > start, "Offloaded core method not found.");
        var wrapper = source[start..end];
        Assert.Contains("Task.Run(", wrapper, StringComparison.Ordinal);
    }

    /// <summary>Records the thread that reads UtcNow inside the offloaded quote read.</summary>
    private sealed class ThreadRecordingTimeSource : ITimeSource
    {
        private readonly ConcurrentBag<int> _threads = new();

        public IReadOnlyCollection<int> Threads => _threads;

        public void Reset() => _threads.Clear();

        public DateTimeOffset UtcNow
        {
            get
            {
                _threads.Add(Environment.CurrentManagedThreadId);
                return new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            }
        }

        public long Timestamp => new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        public TimeSpan Elapsed(long start, long end) => TimeSpan.FromTicks(end - start);

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
