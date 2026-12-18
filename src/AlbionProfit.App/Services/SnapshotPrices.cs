using AlbionProfit.App.Data;

namespace AlbionProfit.App.Services;

/// <summary>Cheapest or city-specific standing sell price for a set of item ids.</summary>
public static class SnapshotPrices
{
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
        return quotes.Where(quote => quote.SellPriceMin > 0)
            .GroupBy(quote => quote.ItemId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => city is null
                    ? group.Min(quote => quote.SellPriceMin)
                    : group.FirstOrDefault(quote => string.Equals(quote.Location, city, StringComparison.Ordinal))?.SellPriceMin
                      ?? group.Min(quote => quote.SellPriceMin),
                StringComparer.Ordinal);
    }

    public static async Task<long> BuyOrderAsync(
        MarketStore store, string server, string itemId, string city, CancellationToken cancellationToken = default)
    {
        var quotes = await store.GetQuotesAsync(server, [itemId], [city], [1], cancellationToken).ConfigureAwait(false);
        return quotes.Where(quote => quote.BuyPriceMax > 0).Select(quote => quote.BuyPriceMax).DefaultIfEmpty(0).Max();
    }
}
