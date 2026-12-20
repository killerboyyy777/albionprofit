using AlbionProfit.App.Capture;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Guards the fix for grid summaries being computed from the 500-row page instead
/// of the full set. The on-screen totals must match the (unlimited) CSV export.
/// </summary>
public sealed class Wave3AggregateTests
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

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    private static string RefreshBody(string file, string nextSignature)
    {
        var source = Source("ViewModels", file);
        const string signature = "private async Task RefreshAsync()";
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start > 0, $"{file}: missing RefreshAsync");
        var end = source.IndexOf(nextSignature, start + signature.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"{file}: missing {nextSignature}");
        return source[start..end];
    }

    [Fact]
    public void LootLogSummaryUsesFullSetWhileGridIsCapped()
    {
        var body = RefreshBody("LootLogViewModel.cs", "private void Export()");
        Assert.Contains("QueryLootsAsync", body);
        Assert.Contains("limit: 0", body);
        Assert.Contains("Rows.ResetWith(loots.Take(EventStore.GridRowLimit))", body);
        Assert.Contains("loots.GroupBy(loot => loot.LooterName", body);
        Assert.Contains("Loot events: {loots.Count}", body);
        Assert.DoesNotContain("Rows.Count", body);
    }

    [Fact]
    public void TradeMonitorSummaryUsesFullSetWhileGridIsCapped()
    {
        var body = RefreshBody("TradeMonitorViewModel.cs", "private static double SignedNetSilver");
        Assert.Contains("QueryTradesAsync", body);
        Assert.Contains("limit: 0", body);
        Assert.Contains("Rows.ResetWith(trades.Take(EventStore.GridRowLimit))", body);
        Assert.Contains("trades.GroupBy(trade => trade.ItemId", body);
        Assert.Contains("trades.GroupBy(trade => trade.Timestamp.Hour", body);
        Assert.Contains("Trades: {trades.Count}", body);
        Assert.DoesNotContain("Rows.Count", body);
    }

    [Fact]
    public void StorageHistorySummaryUsesFullSetWhileGridIsCapped()
    {
        var body = RefreshBody("StorageHistoryViewModel.cs", "private void Export()");
        Assert.Contains("QueryStorageAsync", body);
        Assert.Contains("limit: 0", body);
        Assert.Contains("Rows.ResetWith(rows.Take(HistoryStore.GridRowLimit))", body);
        Assert.Contains("Changes: {rows.Count}", body);
        Assert.DoesNotContain("Rows.Count", body);
    }

    [Fact]
    public void GatheringSummaryUsesFullSetWhileGridIsCapped()
    {
        var body = RefreshBody("GatheringViewModel.cs", "private bool SetProperty");
        Assert.Contains("QueryGatheringAsync", body);
        Assert.Contains("limit: 0", body);
        Assert.Contains("Rows.ResetWith(rows.Take(HistoryStore.GridRowLimit))", body);
        Assert.Contains("rows.GroupBy(row => row.ResourceId", body);
        Assert.Contains("Gathers: {rows.Count}", body);
        Assert.DoesNotContain("Rows.Count", body);
    }

    private static readonly DateTimeOffset At = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private const int SeedCount = 600; // > the 500-row grid page

    [Fact]
    public async Task LootAggregatesCoverRowsBeyondGridPage()
    {
        await using var store = new EventStore(":memory:");
        for (var i = 0; i < SeedCount; i++)
            await store.AddLootAsync(new LootEvent("Alice", "s1", At.AddSeconds(i), "T4_WOOD", 1,
                "Alice", "", "", "Bob", "", "", false, 10.0), $"fp-{i}");

        var grid = await store.QueryLootsAsync("Alice");
        var all = await store.QueryLootsAsync("Alice", limit: 0);

        Assert.Equal(EventStore.GridRowLimit, grid.Count);
        Assert.Equal(SeedCount, all.Count);
        Assert.Equal(SeedCount * 10.0, all.Sum(loot => loot.Value));
        Assert.Equal(EventStore.GridRowLimit, all.Take(EventStore.GridRowLimit).Count());
        Assert.Equal(At.AddSeconds(SeedCount - 1), all[0].Timestamp);
    }

    [Fact]
    public async Task TradeAggregatesCoverRowsBeyondGridPage()
    {
        await using var store = new EventStore(":memory:");
        for (var i = 0; i < SeedCount; i++)
            await store.AddTradeAsync(new TradeEvent("Alice", "s1", At.AddSeconds(i), "sale", "T4_WOOD", 1, 100, 0));

        var grid = await store.QueryTradesAsync("Alice");
        var all = await store.QueryTradesAsync("Alice", limit: 0);

        Assert.Equal(EventStore.GridRowLimit, grid.Count);
        Assert.Equal(SeedCount, all.Count);
        Assert.Equal(SeedCount, all.Sum(trade => trade.Quantity));
        Assert.Equal(SeedCount, all.GroupBy(trade => trade.Timestamp.Hour).Sum(group => group.Count()));
    }

    [Fact]
    public async Task StorageSummaryCoversRowsBeyondGridPage()
    {
        await using var store = new HistoryStore(":memory:");
        for (var i = 0; i < SeedCount; i++)
            await store.AddStorageAsync(new StorageChange("Alice", "s1", At.AddSeconds(i),
                "Bank", "Bridgewatch", "T4_WOOD", 1, i + 1));

        var grid = await store.QueryStorageAsync("Alice");
        var all = await store.QueryStorageAsync("Alice", limit: 0);

        Assert.Equal(HistoryStore.GridRowLimit, grid.Count);
        Assert.Equal(SeedCount, all.Count);
        Assert.Equal(SeedCount, all.Count(row => row.ItemId == "T4_WOOD"));
        Assert.Equal(SeedCount, all.First().Balance);
    }

    [Fact]
    public async Task GatheringSummaryCoversRowsBeyondGridPage()
    {
        await using var store = new HistoryStore(":memory:");
        for (var i = 0; i < SeedCount; i++)
            await store.AddGatheringAsync(new GatheringRecord("Alice", "s1", At.AddSeconds(i),
                "T4_WOOD", 4, 0, 2, "Forest", 10.0));

        var grid = await store.QueryGatheringAsync("Alice");
        var all = await store.QueryGatheringAsync("Alice", limit: 0);

        Assert.Equal(HistoryStore.GridRowLimit, grid.Count);
        Assert.Equal(SeedCount, all.Count);
        Assert.Equal(SeedCount * 2, all.Sum(row => row.Quantity));
        Assert.Equal(SeedCount * 10.0, all.Sum(row => row.Value));
        Assert.Single(all.GroupBy(row => row.ResourceId));
    }
}
