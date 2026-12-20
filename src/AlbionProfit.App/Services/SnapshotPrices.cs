using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;

namespace AlbionProfit.App.Services;

/// <summary>
/// Single price gateway: every view and calculator receives cleaned asks, never raw ones.
/// </summary>
public static class SnapshotPrices
{
    private static readonly PriceCleaner Cleaner = new();

    public static async Task<IReadOnlyDictionary<string, long>> LoadAsync(
        MarketStore store,
        string server,
        IReadOnlyList<string> itemIds,
        string? city = null,
        CancellationToken cancellationToken = default)
    {
        if (itemIds.Count == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        var quotes = await store.GetQuotesAsync(
            server, itemIds, AodpOptions.DefaultLocations, [1], cancellationToken).ConfigureAwait(false);
        var normals = await store.GetNormalsAsync(server, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;

        return quotes.Where(quote => quote.SellPriceMin > 0)
            .Select(quote => new
            {
                quote.ItemId,
                quote.Location,
                Price = Cleaner.CleanAsk(
                    quote.SellPriceMin,
                    Normal(normals, quote.ItemId, quote.Quality),
                    quote.SellPriceMinAt,
                    now,
                    PriceKind.CityAsk,
                    artifact: IsArtifact(quote.ItemId)).Value
            })
            .Where(entry => entry.Price > 0)
            .GroupBy(entry => entry.ItemId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => city is null
                    ? group.Min(entry => entry.Price)
                    : group.Where(entry => string.Equals(entry.Location, city, StringComparison.Ordinal))
                        .Select(entry => entry.Price).DefaultIfEmpty(group.Min(entry => entry.Price)).Min(),
                StringComparer.Ordinal);
    }

    /// <summary>One quote query for all cities; results keyed by (item, city, quality).</summary>
    public static async Task<IReadOnlyDictionary<string, long>> LoadByCityAsync(
        MarketStore store, string server, IReadOnlyList<string> itemIds, IReadOnlyList<string> cities,
        CancellationToken cancellationToken = default)
    {
        if (itemIds.Count == 0 || cities.Count == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        var quotes = await store.GetQuotesAsync(server, itemIds, cities, [1], cancellationToken).ConfigureAwait(false);
        var normals = await store.GetNormalsAsync(server, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var cleaned = quotes.Where(quote => quote.SellPriceMin > 0)
            .Select(quote => new
            {
                quote.ItemId,
                quote.Location,
                quote.Quality,
                Price = Cleaner.CleanAsk(quote.SellPriceMin,
                    Normal(normals, quote.ItemId, quote.Quality), quote.SellPriceMinAt, now,
                    PriceKind.CityAsk, artifact: IsArtifact(quote.ItemId)).Value
            })
            .Where(entry => entry.Price > 0)
            .ToArray();

        // Preserve LoadAsync's behavior: a city without a quote falls back to the
        // item's minimum across the other cities instead of yielding a missing price.
        var itemMinimums = cleaned.GroupBy(entry => MarketQuote.KeyFor(entry.ItemId, "", entry.Quality),
                StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Min(entry => entry.Price), StringComparer.Ordinal);

        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var itemId in itemIds.Distinct(StringComparer.Ordinal))
            foreach (var city in cities.Distinct(StringComparer.Ordinal))
            {
                var fallbackKey = MarketQuote.KeyFor(itemId, "", 1);
                var key = MarketQuote.KeyFor(itemId, city, 1);
                result[key] = cleaned.Where(entry => entry.ItemId == itemId && entry.Location == city && entry.Quality == 1)
                    .Select(entry => entry.Price).DefaultIfEmpty(
                        itemMinimums.GetValueOrDefault(fallbackKey)).Min();
            }
        return result;
    }

    public static async Task<long> BuyOrderAsync(
        MarketStore store, string server, string itemId, string city, CancellationToken cancellationToken = default)
    {
        var quotes = await store.GetQuotesAsync(server, [itemId], [city], [1], cancellationToken).ConfigureAwait(false);
        var normals = await store.GetNormalsAsync(server, cancellationToken).ConfigureAwait(false);
        var normal = Normal(normals, itemId, 1);
        var live = quotes.Where(quote => quote.BuyPriceMax > 0).Select(quote => quote.BuyPriceMax)
            .DefaultIfEmpty(0).Max();
        return Cleaner.BlackMarket(live > 0 ? live : null, null, null, normal).Value;
    }

    /// <summary>Batch equivalent of BuyOrderAsync: one quote query for many item ids.</summary>
    public static async Task<IReadOnlyDictionary<string, long>> BuyOrdersAsync(
        MarketStore store, string server, IReadOnlyList<string> itemIds, string city,
        CancellationToken cancellationToken = default)
    {
        if (itemIds.Count == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        var quotes = await store.GetQuotesAsync(server, itemIds, [city], [1], cancellationToken).ConfigureAwait(false);
        var normals = await store.GetNormalsAsync(server, cancellationToken).ConfigureAwait(false);
        var bestByItem = quotes.Where(quote => quote.BuyPriceMax > 0)
            .GroupBy(quote => quote.ItemId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(quote => quote.BuyPriceMax), StringComparer.Ordinal);
        return itemIds.Distinct(StringComparer.Ordinal).ToDictionary(
            id => id,
            id => Cleaner.BlackMarket(bestByItem.TryGetValue(id, out var live) && live > 0 ? live : null,
                null, null, Normal(normals, id, 1)).Value,
            StringComparer.Ordinal);
    }

    private static long Normal(IReadOnlyDictionary<string, MarketNormal> normals, string itemId, int quality) =>
        normals.GetValueOrDefault(MarketQuote.KeyFor(itemId, "", quality))?.Normal ?? 0;

    private static bool IsArtifact(string itemId) =>
        itemId.Contains("ARTEFACT", StringComparison.Ordinal)
        || itemId.Contains("AVALON", StringComparison.Ordinal);
}
