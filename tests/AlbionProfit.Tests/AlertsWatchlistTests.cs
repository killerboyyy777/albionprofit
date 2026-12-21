using AlbionProfit.App.Calc;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 1: watched items must not be lost to the collector's top-20 price cut.
/// The hot set puts watchlist ids first, and the collector unions every watchlist id
/// with that cut, so a watched item ranked 21+ still gets priced, alerted and collected.
/// Pure seams (ComposeHotSet, PricedIds, RefreshHotSet(derived)) keep these tests
/// independent of a live capture, watchlist store or item catalogue.
/// </summary>
[Collection("StaticAppServices")]
public sealed class AlertsWatchlistTests
{
    private const string Watched = "T4_WATCHED_ITEM";

    private static string[] Derived(int count) =>
        Enumerable.Range(0, count).Select(i => $"T4_DERIVED_{i:D3}").ToArray();

    [Fact]
    public void WatchlistIdsComeFirstAndSurvive250DerivedIds()
    {
        var derived = Derived(250);

        var hot = AppServices.ComposeHotSet(derived, new[] { Watched });

        Assert.Equal(Watched, hot[0]);          // watchlist goes FIRST, not after 250 derived ids
        Assert.Contains(Watched, hot);
        Assert.Equal(251, hot.Count);
        Assert.Equal(derived, hot.Skip(1).ToArray());
    }

    [Fact]
    public void ComposeHotSetDedupsAndCapsAt500()
    {
        var watchlist = Enumerable.Range(0, 600).Select(i => $"T4_WATCH_{i:D4}").ToArray();

        var hot = AppServices.ComposeHotSet(Derived(250), watchlist);

        Assert.Equal(500, hot.Count);            // 500-item cap retained
        Assert.Equal(watchlist.Take(500).ToArray(), hot); // watchlist fills the cap first

        var deduped = AppServices.ComposeHotSet(new[] { "T4_SHARED", "T4_OTHER" },
            new[] { "T4_SHARED" });
        Assert.Equal(new[] { "T4_SHARED", "T4_OTHER" }, deduped);
    }

    [Fact]
    public void CollectorPricesWatchlistItemBeyondTop20()
    {
        // Old ordering: 250 derived ids first, watched item appended at index 250.
        var hotSet = Derived(250).Append(Watched).ToArray();
        Assert.DoesNotContain(Watched, hotSet.Take(20)); // top-20 cut alone would drop it

        var priced = OpportunityCollector.PricedIds(hotSet, new[] { Watched });

        Assert.Contains(Watched, priced);
        Assert.Equal(21, priced.Length);          // top 20 + the one watched item, deduped
    }

    [Fact]
    public void CollectorPricesEveryWatchlistIdEvenBeyondTwenty()
    {
        var hotSet = Derived(250);
        var watchlist = Enumerable.Range(0, 30).Select(i => $"T4_WATCH_{i:D3}").ToArray();

        var priced = OpportunityCollector.PricedIds(hotSet, watchlist);

        // More than 20 watched items: unioning the whole watchlist still prices them all.
        foreach (var id in watchlist)
            Assert.Contains(id, priced);
    }

    [Fact]
    public void RefreshedHotSetKeepsWatchlistItemWithinCollectorPricedIds()
    {
        var savedWatchlist = AppServices.WatchlistHotIds;
        var savedHot = AppServices.CurrentHotSet;
        try
        {
            // A profile-derived set where the watched item would rank 251st.
            var derived = Derived(250).Append(Watched).ToArray();
            AppServices.SetWatchlistHotIds(new[] { Watched });
            AppServices.RefreshHotSet(derived);

            Assert.Equal(Watched, AppServices.CurrentHotSet[0]);
            var priced = OpportunityCollector.PricedIds(
                AppServices.CurrentHotSet, AppServices.WatchlistHotIds);
            Assert.Contains(Watched, priced);
        }
        finally
        {
            AppServices.SetWatchlistHotIds(savedWatchlist);
            var watch = new HashSet<string>(savedWatchlist, StringComparer.Ordinal);
            AppServices.RefreshHotSet(savedHot.Where(id => !watch.Contains(id)).ToArray());
        }
    }
}
