using System.Diagnostics;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Guards the aggregate-plus-limit split (minors 7-9). Every summary/ranking/bucket
/// is now computed by one SQL query, while the grid reads only the newest 500 rows.
/// These tests seed more than one grid page and compare the SQL aggregates against
/// the full-set calculation the views used before the split, so no capability is lost.
/// </summary>
public sealed class PerfAggregatesTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private const int SeedCount = 700; // > GridRowLimit (500)

    // ---------------------------------------------------------------- fix 7: storage

    [Fact]
    public async Task StorageSummaryMatchesFullSetBeyondGridPage()
    {
        await using var store = new HistoryStore(":memory:");
        for (var i = 0; i < SeedCount; i++)
            await store.AddStorageAsync(new StorageChange("Alice", "s1", At.AddSeconds(i),
                "Bank", "Bridgewatch", "T4_WOOD", 1, i + 1));
        // Rows that the filtered set must exclude.
        for (var i = 0; i < 60; i++)
        {
            await store.AddStorageAsync(new StorageChange("Bob", "s1", At.AddSeconds(-100 - i),
                "Bank", "Bridgewatch", "T4_WOOD", 1, 1));
            await store.AddStorageAsync(new StorageChange("Alice", "s1", At.AddSeconds(-200 - i),
                "Chest", "Martlock", "T5_STONE", 1, 2));
        }

        var full = await store.QueryStorageAsync("Alice", "Bank", "Bridgewatch", "T4_WOOD", limit: 0);
        var grid = await store.QueryStorageAsync("Alice", "Bank", "Bridgewatch", "T4_WOOD");
        var totals = await store.GetStorageTotalsAsync("Alice", "Bank", "Bridgewatch", "T4_WOOD");
        var unfiltered = await store.GetStorageTotalsAsync();

        Assert.Equal(SeedCount, full.Count);
        Assert.Equal(HistoryStore.GridRowLimit, grid.Count);
        Assert.Equal(full.Count, totals.Changes);
        Assert.Equal(full[0].Balance, totals.LatestBalance);
        Assert.Equal(SeedCount, totals.LatestBalance);
        Assert.Equal(SeedCount + 120, unfiltered.Changes);
    }

    [Fact]
    public async Task StorageSummaryOnEmptySetIsZero()
    {
        await using var store = new HistoryStore(":memory:");
        var totals = await store.GetStorageTotalsAsync("Nobody");
        Assert.Equal(0, totals.Changes);
        Assert.Equal(0, totals.LatestBalance);
    }

    // ---------------------------------------------------------------- fix 7: loot

    [Fact]
    public async Task LootAggregatesMatchFullSetBeyondGridPage()
    {
        await using var store = new EventStore(":memory:");
        var looters = new[] { "LooterA", "LooterB", "LooterC" };
        for (var i = 0; i < SeedCount; i++)
            await store.AddLootAsync(new LootEvent("Alice", "s1", At.AddSeconds(i),
                "T4_WOOD_" + (i % 3), 1, looters[i % looters.Length], "", "",
                "Victim", "", "", false, 10.0 + (i % 7)), $"fp-{i}");
        // Excluded by the prefix and by the character filter.
        for (var i = 0; i < 60; i++)
        {
            await store.AddLootAsync(new LootEvent("Alice", "s1", At.AddSeconds(-100 - i),
                "T5_STONE_1", 1, "LooterZ", "", "", "Victim", "", "", false, 999.0), $"other-{i}");
            await store.AddLootAsync(new LootEvent("Bob", "s1", At.AddSeconds(-200 - i),
                "T4_WOOD_1", 1, "LooterZ", "", "", "Victim", "", "", false, 999.0), $"bob-{i}");
        }

        const string prefix = "T4_WOOD_";
        var full = await store.QueryLootsAsync("Alice", null, prefix, limit: 0);
        var grid = await store.QueryLootsAsync("Alice", null, prefix);
        var totals = await store.GetLootTotalsAsync("Alice", prefix);
        var players = await store.QueryLootPlayerAggregatesAsync("Alice", prefix);

        var expected = full.GroupBy(loot => loot.LooterName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => (Items: group.Count(), Value: group.Sum(loot => loot.Value)));

        Assert.Equal(SeedCount, full.Count);
        Assert.Equal(EventStore.GridRowLimit, grid.Count);
        Assert.Equal(full.Count, totals.Events);
        Assert.Equal(expected.Count, totals.Players);
        Assert.Equal(expected.Count, players.Count);
        foreach (var player in players)
        {
            var want = expected[player.Player];
            Assert.Equal(want.Items, player.Items);
            Assert.Equal(want.Value, player.Value, 6);
        }
        Assert.Equal(expected.Values.Sum(entry => entry.Value), players.Sum(entry => entry.Value), 6);
        Assert.Equal(players.Select(entry => entry.Value).OrderByDescending(value => value),
            players.Select(entry => entry.Value));
    }

    // ---------------------------------------------------------------- fix 8: trades

    [Fact]
    public async Task TradeAggregatesMatchFullSetBeyondGridPage()
    {
        await using var store = new EventStore(":memory:");
        var kinds = new[] { "sale", "purchase", "mail", "other" };
        var items = new[] { "T4_WOOD", "T5_STONE", "T6_ORE" };
        for (var i = 0; i < SeedCount; i++)
            await store.AddTradeAsync(new TradeEvent("Alice", "s1", At.AddMinutes(i),
                kinds[i % kinds.Length], items[i % items.Length], (i % 4) + 1, 100 + i, i % 5));
        // Excluded by the session and character filters.
        for (var i = 0; i < 60; i++)
        {
            await store.AddTradeAsync(new TradeEvent("Alice", "s2", At.AddMinutes(-100 - i),
                "sale", "T4_WOOD", 1, 999, 0));
            await store.AddTradeAsync(new TradeEvent("Bob", "s1", At.AddMinutes(-200 - i),
                "sale", "T4_WOOD", 1, 999, 0));
        }

        var full = await store.QueryTradesAsync("Alice", "s1", limit: 0);
        var grid = await store.QueryTradesAsync("Alice", "s1");
        var totals = await store.GetTradeTotalsAsync("Alice", "s1");
        var ranking = await store.QueryTradeItemAggregatesAsync("Alice", "s1");
        var hours = await store.QueryTradeHourAggregatesAsync("Alice", "s1");

        var expectedItems = full.GroupBy(trade => trade.ItemId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => (Quantity: group.Sum(trade => trade.Quantity),
                    Net: group.Sum(TradeMonitorViewModel.ExpectedNetSilver)));
        var expectedHours = full.GroupBy(trade => trade.Timestamp.Hour)
            .ToDictionary(group => group.Key,
                group => (Net: group.Sum(TradeMonitorViewModel.ExpectedNetSilver), Trades: group.Count()));

        Assert.Equal(SeedCount, full.Count);
        Assert.Equal(EventStore.GridRowLimit, grid.Count);
        Assert.Equal(full.Count, totals.Trades);
        Assert.Equal(expectedItems.Count, totals.Items);
        Assert.Equal(expectedItems.Count, ranking.Count);
        foreach (var row in ranking)
        {
            var want = expectedItems[row.ItemId];
            Assert.Equal(want.Quantity, row.Quantity);
            Assert.Equal(want.Net, row.NetSilver, 6);
        }
        Assert.Equal(expectedHours.Count, hours.Count);
        foreach (var bucket in hours)
        {
            var want = expectedHours[bucket.Hour];
            Assert.Equal(want.Trades, bucket.Trades);
            Assert.Equal(want.Net, bucket.NetSilver, 6);
        }
        Assert.Equal(expectedHours.Keys.OrderBy(hour => hour), hours.Select(bucket => bucket.Hour));
        Assert.Equal(expectedItems.Values.Sum(entry => entry.Net), ranking.Sum(row => row.NetSilver), 6);
    }

    [Fact]
    public async Task TradeAggregatesOnEmptySetAreEmpty()
    {
        await using var store = new EventStore(":memory:");
        Assert.Equal(new TradeTotals(0, 0), await store.GetTradeTotalsAsync("Nobody"));
        Assert.Empty(await store.QueryTradeItemAggregatesAsync("Nobody"));
        Assert.Empty(await store.QueryTradeHourAggregatesAsync("Nobody"));
        Assert.Equal(new LootTotals(0, 0), await store.GetLootTotalsAsync("Nobody"));
        Assert.Empty(await store.QueryLootPlayerAggregatesAsync("Nobody"));
    }

    // ---------------------------------------------------------------- fix 9: optimizer

    [Fact]
    public void RankingSignatureIsStableWhenNothingChangedAndInvalidatesOnInputChange()
    {
        var weights = new OptimizerWeights();
        var signature = OptimizerViewModel.RankingSignature(1, weights);

        // Same character/weights as a previous pass -> the last AllRanked can be reused.
        Assert.Equal(signature, OptimizerViewModel.RankingSignature(1, new OptimizerWeights()));
        Assert.Equal(signature, OptimizerViewModel.RankingSignature(1, weights.Clone()));

        // A character switch or a weight change must force a fresh collect and rank.
        Assert.NotEqual(signature, OptimizerViewModel.RankingSignature(2, weights));
        var changed = weights.Clone();
        changed.Roi = 0.99;
        Assert.NotEqual(signature, OptimizerViewModel.RankingSignature(1, changed));

        Assert.True(OptimizerViewModel.IsCurrent(1, 1, weightsLoaded: true));
        Assert.False(OptimizerViewModel.IsCurrent(1, 2, weightsLoaded: true));
        Assert.False(OptimizerViewModel.IsCurrent(1, 1, weightsLoaded: false));
    }

    [Fact]
    public void ActivationAndDashboardShareOneRankedResult()
    {
        var optimizer = Source("ViewModels", "OptimizerViewModel.cs");
        Assert.Contains("public async Task RecalculateAsync(bool force = false)", optimizer);
        Assert.Contains("_rankedSignature", optimizer);
        Assert.Contains("string.Equals(_rankedSignature, signature, StringComparison.Ordinal)", optimizer);
        Assert.Contains("RecalculateCommand = new RelayCommand(() => RecalculateAsync(force: true))", optimizer);

        var dashboard = Source("ViewModels", "DashboardViewModel.cs");
        Assert.Contains("AppServices.OptimizerViewModel.RecalculateAsync()", dashboard);
        Assert.Contains("AppServices.OptimizerViewModel.AllRanked", dashboard);
        Assert.DoesNotContain("Collector.CollectAsync", dashboard);
    }

    // ---------------------------------------------------------------- timing evidence

    /// <summary>
    /// Data-layer timing evidence for the grid/summary split. No time assertion
    /// (machines differ); the numbers are reported from a detailed console run.
    /// </summary>
    [Fact]
    public async Task AggregateQueriesAvoidMaterialisingFullTables()
    {
        await using var events = new EventStore(":memory:");
        await using var history = new HistoryStore(":memory:");
        for (var i = 0; i < 2000; i++)
        {
            await events.AddTradeAsync(new TradeEvent("Alice", "s1", At.AddMinutes(i),
                i % 3 == 0 ? "purchase" : "sale", "T4_WOOD", 1, 100 + i, i % 5));
            await events.AddLootAsync(new LootEvent("Alice", "s1", At.AddMinutes(i),
                "T4_WOOD_1", 1, "LooterA", "", "", "Victim", "", "", false, 10.0), $"fp-{i}");
            await history.AddStorageAsync(new StorageChange("Alice", "s1", At.AddMinutes(i),
                "Bank", "Bridgewatch", "T4_WOOD", 1, i + 1));
        }

        // Old view path: read the whole filtered table, then group/count on the UI thread.
        var sw = Stopwatch.StartNew();
        var fullTrades = await events.QueryTradesAsync(limit: 0);
        var tradeGroups = fullTrades.GroupBy(trade => trade.ItemId, StringComparer.Ordinal)
            .Select(group => (group.Key, group.Sum(trade => trade.Quantity),
                group.Sum(TradeMonitorViewModel.ExpectedNetSilver))).ToArray();
        var fullLoots = await events.QueryLootsAsync(limit: 0);
        var lootPlayers = fullLoots.GroupBy(loot => loot.LooterName, StringComparer.Ordinal)
            .Select(group => (group.Key, group.Count(), group.Sum(loot => loot.Value))).ToArray();
        var fullStorage = await history.QueryStorageAsync(limit: 0);
        var storageSummary = (fullStorage.Count, fullStorage[0].Balance);
        var oldMs = sw.Elapsed.TotalMilliseconds;

        // New path: one SQL aggregate per summary/ranking/bucket group + a 500-row grid.
        sw.Restart();
        var tradeTotals = await events.GetTradeTotalsAsync();
        var ranking = await events.QueryTradeItemAggregatesAsync();
        var hours = await events.QueryTradeHourAggregatesAsync();
        var tradeGrid = await events.QueryTradesAsync();
        var lootTotals = await events.GetLootTotalsAsync();
        var players = await events.QueryLootPlayerAggregatesAsync();
        var lootGrid = await events.QueryLootsAsync();
        var storageTotals = await history.GetStorageTotalsAsync();
        var storageGrid = await history.QueryStorageAsync();
        var newMs = sw.Elapsed.TotalMilliseconds;

        Console.WriteLine($"[PerfAggregates] 2000 rows/path - full read + in-memory grouping: {oldMs:F2} ms; " +
                          $"SQL aggregates + 500-row grids: {newMs:F2} ms " +
                          $"(rows materialised per path {fullTrades.Count}/{fullLoots.Count}/{fullStorage.Count} " +
                          $"-> {tradeGrid.Count}/{lootGrid.Count}/{storageGrid.Count}).");
        Assert.Equal(2000, tradeTotals.Trades);
        Assert.Equal(2000, lootTotals.Events);
        Assert.Equal(2000, storageTotals.Changes);
        Assert.Equal(storageSummary.Count, storageTotals.Changes);
        Assert.Equal(storageSummary.Balance, storageTotals.LatestBalance);
        Assert.Equal(lootPlayers.Length, players.Count);
        Assert.Equal(EventStore.GridRowLimit, tradeGrid.Count);
        Assert.Equal(EventStore.GridRowLimit, lootGrid.Count);
        Assert.Equal(HistoryStore.GridRowLimit, storageGrid.Count);
        Assert.Single(tradeGroups);
        Assert.Single(ranking);
        Assert.NotEmpty(hours);
    }

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("Repo root not found.");
        }
    }

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));
}
