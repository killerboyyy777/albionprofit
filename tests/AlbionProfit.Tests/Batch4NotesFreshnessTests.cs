using System.Globalization;
using System.Windows.Data;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Services;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Batch 4: the Notes-clipping fix (finding 7) and the one freshness rule shared by
/// SnapshotPrices.IsFresh and FreshPrice.IsStale.
/// </summary>
public sealed class Batch4NotesFreshnessTests
{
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

    private static string Read(string relativePath) =>
        File.ReadAllText(Path.Combine(RepoRoot, relativePath));

    private static string Source(params string[] parts) =>
        Read(Path.Combine(new[] { "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    // ---- Finding 7: Notes shows one line; full text lives in the ToolTip ----

    [Fact]
    public void JournalNotesColumnTrimsNewlinesAndKeepsFullTextInTooltip()
    {
        var xaml = Source("Views", "JournalView.xaml");

        // The whole fixed-height / recycling layout and every column stays intact.
        Assert.Contains("EnableRowVirtualization=\"True\"", xaml);
        Assert.Contains("VirtualizingPanel.VirtualizationMode=\"Recycling\"", xaml);
        Assert.Contains("RowHeight=\"24\"", xaml);
        Assert.Contains("ColumnHeaderHeight=\"26\"", xaml);
        Assert.Contains("ItemsSource=\"{Binding RowsView}\"", xaml);
        Assert.Contains("SelectedItem=\"{Binding SelectedRow}\"", xaml);
        Assert.Contains("CanUserSortColumns=\"True\"", xaml);
        Assert.Contains("Width=\"*\"", xaml);
        Assert.DoesNotContain("TextWrapping=\"Wrap\"", xaml); // no variable-height wrapping template
        foreach (var header in new[] { "When", "Character", "Kind", "Item", "Qty", "Realized", "Projected", "Notes" })
            Assert.Contains($"Header=\"{header}\"", xaml);
        Assert.Contains("ShowEmptyState", xaml); // empty-state invitation unchanged

        // The Notes cell normalises its text to one line and exposes the original via ToolTip.
        Assert.Contains("SortMemberPath=\"Notes\"", xaml);
        Assert.Contains("Converter={StaticResource SingleLineNotesConverter}", xaml);
        Assert.Contains("ToolTip=\"{Binding Notes}\"", xaml);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", xaml);

        IValueConverter converter = new SingleLineNotesConverter();
        var displayed = (string)converter.Convert("first\r\nsecond\nthird\tfourth",
            typeof(string), null!, CultureInfo.InvariantCulture);
        Assert.Equal("first second third fourth", displayed);
        Assert.DoesNotContain("\r", displayed);
        Assert.DoesNotContain("\n", displayed);
        Assert.Equal(string.Empty, converter.Convert(null, typeof(string), null!, CultureInfo.InvariantCulture));
    }

    // ---- Freshness: one rule, undated quotes stale/missing in both helpers ----

    [Fact]
    public async Task UndatedQuotesAreStaleInBothSnapshotAndFreshPriceHelpers()
    {
        var now = DateTimeOffset.UtcNow;
        var expiry = (now + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds();
        await using var store = new MarketStore(":memory:");
        await store.UpsertQuotesAsync([
            new MarketQuote("europe", "FRESH", "Bridgewatch", 1,
                100, now, 0, null, now, QuoteSource.Rest, expiry),
            new MarketQuote("europe", "STALE", "Bridgewatch", 1,
                200, now - TimeSpan.FromHours(3), 0, null, now, QuoteSource.Rest, expiry),
            new MarketQuote("europe", "UNDATED", "Bridgewatch", 1,
                300, null, 0, null, now, QuoteSource.Rest, expiry)
        ]);

        // SnapshotPrices: dated-fresh reads, dated-stale and undated are missing (0).
        var prices = await SnapshotPrices.LoadAsync(store, "europe", ["FRESH", "STALE", "UNDATED"]);
        Assert.Equal(100, prices.GetValueOrDefault("FRESH"));
        Assert.Equal(0, prices.GetValueOrDefault("STALE"));
        Assert.Equal(0, prices.GetValueOrDefault("UNDATED"));

        // FreshPrice.IsStale agrees for all three cases under the same window.
        var maxAge = SnapshotPrices.PriceStaleness.MaxAge;
        Assert.False(new FreshPrice(100, now, "snapshot").IsStale(now, maxAge));
        Assert.True(new FreshPrice(200, now - TimeSpan.FromHours(3), "snapshot").IsStale(now, maxAge));
        Assert.True(new FreshPrice(300, null, "snapshot").IsStale(now, maxAge));
    }
}
