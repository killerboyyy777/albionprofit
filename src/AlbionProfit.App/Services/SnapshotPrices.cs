using System.Globalization;
using System.Windows.Data;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;

namespace AlbionProfit.App.Services;

/// <summary>
/// Single price gateway: every view and calculator receives cleaned asks, never raw ones.
///
/// ONE staleness rule applies to all four reads below, and it is the SAME rule as
/// <see cref="FreshPrice.IsStale"/>: a quote is usable only when it carries a date AND
/// that date is within PriceStaleness.MaxAge. An undated quote cannot have its age
/// verified, so it is missing (0), never a price. The two-hour default matches
/// FlipFilterOptions.MaxPriceAge so snapshots and the flip scanner agree on what is
/// fresh; callers may widen the window with the optional maxAge parameter. A missing
/// quote is never borrowed from another city - a city with no quote of its own reads 0.
/// </summary>
public static class SnapshotPrices
{
    private static readonly PriceCleaner Cleaner = new();

    /// <summary>The shared staleness rule for every SnapshotPrices read (two hours).</summary>
    public static class PriceStaleness
    {
        public static readonly TimeSpan MaxAge = TimeSpan.FromHours(2);
    }

    public static async Task<IReadOnlyDictionary<string, long>> LoadAsync(
        MarketStore store,
        string server,
        IReadOnlyList<string> itemIds,
        string? city = null,
        CancellationToken cancellationToken = default,
        TimeSpan? maxAge = null)
    {
        if (itemIds.Count == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        var quotes = await store.GetQuotesAsync(
            server, itemIds, AodpOptions.DefaultLocations, [1], cancellationToken).ConfigureAwait(false);
        var normals = await store.GetNormalsAsync(server, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var effectiveMaxAge = maxAge ?? PriceStaleness.MaxAge;

        return quotes.Where(quote => quote.SellPriceMin > 0
                && IsFresh(quote.SellPriceMinAt, now, effectiveMaxAge))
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
                        // No cross-city fallback: a city without its own quote is missing (0).
                        .Select(entry => entry.Price).DefaultIfEmpty(0).Min(),
                StringComparer.Ordinal);
    }

    /// <summary>One quote query for all cities; results keyed by (item, city, quality).</summary>
    public static async Task<IReadOnlyDictionary<string, long>> LoadByCityAsync(
        MarketStore store, string server, IReadOnlyList<string> itemIds, IReadOnlyList<string> cities,
        CancellationToken cancellationToken = default, TimeSpan? maxAge = null)
    {
        if (itemIds.Count == 0 || cities.Count == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        var quotes = await store.GetQuotesAsync(server, itemIds, cities, [1], cancellationToken).ConfigureAwait(false);
        var normals = await store.GetNormalsAsync(server, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var effectiveMaxAge = maxAge ?? PriceStaleness.MaxAge;
        var cleaned = quotes.Where(quote => quote.SellPriceMin > 0
                && IsFresh(quote.SellPriceMinAt, now, effectiveMaxAge))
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

        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var itemId in itemIds.Distinct(StringComparer.Ordinal))
            foreach (var city in cities.Distinct(StringComparer.Ordinal))
            {
                var key = MarketQuote.KeyFor(itemId, city, 1);
                // No cross-city fallback: a city without its own fresh quote reads 0,
                // never the minimum from a different city (the old leak).
                result[key] = cleaned.Where(entry => entry.ItemId == itemId
                        && entry.Location == city && entry.Quality == 1)
                    .Select(entry => entry.Price).DefaultIfEmpty(0).Min();
            }
        return result;
    }

    public static async Task<long> BuyOrderAsync(
        MarketStore store, string server, string itemId, string city,
        CancellationToken cancellationToken = default, TimeSpan? maxAge = null)
    {
        var quotes = await store.GetQuotesAsync(server, [itemId], [city], [1], cancellationToken).ConfigureAwait(false);
        var normals = await store.GetNormalsAsync(server, cancellationToken).ConfigureAwait(false);
        var normal = Normal(normals, itemId, 1);
        var now = DateTimeOffset.UtcNow;
        var effectiveMaxAge = maxAge ?? PriceStaleness.MaxAge;
        var live = quotes.Where(quote => quote.BuyPriceMax > 0
                && IsFresh(quote.BuyPriceMaxAt, now, effectiveMaxAge))
            .Select(quote => quote.BuyPriceMax).DefaultIfEmpty(0).Max();
        return Cleaner.BlackMarket(live > 0 ? live : null, null, null, normal).Value;
    }

    /// <summary>Batch equivalent of BuyOrderAsync: one quote query for many item ids.</summary>
    public static async Task<IReadOnlyDictionary<string, long>> BuyOrdersAsync(
        MarketStore store, string server, IReadOnlyList<string> itemIds, string city,
        CancellationToken cancellationToken = default, TimeSpan? maxAge = null)
    {
        if (itemIds.Count == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        var quotes = await store.GetQuotesAsync(server, itemIds, [city], [1], cancellationToken).ConfigureAwait(false);
        var normals = await store.GetNormalsAsync(server, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var effectiveMaxAge = maxAge ?? PriceStaleness.MaxAge;
        var bestByItem = quotes.Where(quote => quote.BuyPriceMax > 0
                && IsFresh(quote.BuyPriceMaxAt, now, effectiveMaxAge))
            .GroupBy(quote => quote.ItemId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(quote => quote.BuyPriceMax), StringComparer.Ordinal);
        return itemIds.Distinct(StringComparer.Ordinal).ToDictionary(
            id => id,
            id => Cleaner.BlackMarket(bestByItem.TryGetValue(id, out var live) && live > 0 ? live : null,
                null, null, Normal(normals, id, 1)).Value,
            StringComparer.Ordinal);
    }

    /// <summary>
    /// The one staleness check used by every snapshot read. Kept in lock-step with
    /// <see cref="FreshPrice.IsStale"/>: an undated quote is MISSING because its age
    /// cannot be verified, and a dated quote older than the effective window is stale.
    /// Only a dated quote inside the window reaches PriceCleaner (which applies its own,
    /// wider absolute-age caps after this check).
    /// </summary>
    private static bool IsFresh(DateTimeOffset? asOf, DateTimeOffset now, TimeSpan maxAge) =>
        asOf.HasValue && now - asOf.Value <= maxAge;

    private static long Normal(IReadOnlyDictionary<string, MarketNormal> normals, string itemId, int quality) =>
        normals.GetValueOrDefault(MarketQuote.KeyFor(itemId, "", quality))?.Normal ?? 0;

    private static bool IsArtifact(string itemId) =>
        itemId.Contains("ARTEFACT", StringComparison.Ordinal)
        || itemId.Contains("AVALON", StringComparison.Ordinal);
}

/// <summary>
/// Display helper for the Journal grid. Notes imported from CSV may contain embedded
/// CR/LF inside a quoted field (JournalService.ParseCsv keeps them verbatim). The
/// grid's fixed 24 px row would clip those extra lines, so this collapses separators
/// into single spaces and trims the result for the cell; the grid's ToolTip binds to
/// the original Notes so no text is lost. Lives with SnapshotPrices only because this
/// batch's file set is fixed - it is otherwise independent of price reads.
/// </summary>
public sealed class SingleLineNotesConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text && !string.IsNullOrWhiteSpace(text)
            ? string.Join(" ", text.Split(['\r', '\n', '\t'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException("Notes are display-only in the grid; editing uses the draft fields.");
}
