using AlbionProfit.App.Data;

namespace AlbionProfit.App.Calc;

public sealed record HistoryStat(double Volume, double Median);

/// <summary>Seven-day volume and median price per item/city/quality from AODP history.</summary>
public static class HistoryStats
{
    public static async Task<IReadOnlyDictionary<string, HistoryStat>> LoadAsync(
        AodpClient client,
        IReadOnlyList<string> itemIds,
        IReadOnlyList<string> locations,
        IReadOnlyList<int> qualities,
        CancellationToken cancellationToken = default)
    {
        if (itemIds.Count == 0) return new Dictionary<string, HistoryStat>(StringComparer.Ordinal);

        var query = new AodpQuery
        {
            Locations = locations,
            Qualities = qualities,
            TimeScale = "24",
            Count = 7
        };
        var blocks = await client.GetHistoryDataAsync(itemIds, query, cancellationToken).ConfigureAwait(false);

        var result = new Dictionary<string, HistoryStat>(StringComparer.Ordinal);
        foreach (var group in blocks.GroupBy(block =>
                     MarketQuote.KeyFor(block.ItemId, block.Location, block.Quality), StringComparer.Ordinal))
        {
            var points = group.SelectMany(block => block.Data ?? [])
                .OrderBy(point => point.Timestamp, StringComparer.Ordinal)
                .TakeLast(7)
                .ToArray();
            if (points.Length == 0) continue;

            result[group.Key] = new HistoryStat(
                points.Sum(point => point.ItemCount),
                Median(points.Select(point => point.AvgPrice).ToArray()));
        }
        return result;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(value => value).ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2d;
    }
}
