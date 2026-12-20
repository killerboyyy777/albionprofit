using System.Globalization;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;

namespace AlbionProfit.App.Calc;

/// <summary>
/// Caerleon buy to Black Market instant sell. If the snapshot is old or missing,
/// the standing orders behind the quotes are fetched from the orderbook endpoint.
/// </summary>
public sealed class BlackMarketScanner
{
    private const string Caerleon = "Caerleon";
    private const string BlackMarket = "Black Market";

    private readonly IMarketQuoteStore _store;
    private readonly AodpClient _client;
    private readonly ItemCatalog _catalog;
    private readonly ITimeSource _time;
    private readonly PriceCleaner _cleaner = new();

    public BlackMarketScanner(IMarketQuoteStore store, AodpClient client, ItemCatalog catalog, ITimeSource time)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public async Task<IReadOnlyList<FlipResult>> ScanAsync(
        string server,
        IReadOnlyList<string> itemIds,
        AccountSettings account,
        CharacterProfile profile,
        TimeSpan timePerAction,
        TimeSpan snapshotMaxAge,
        FlipFilterOptions? filters = null,
        CancellationToken cancellationToken = default)
    {
        var options = filters ?? new FlipFilterOptions();
        var locations = new[] { Caerleon, BlackMarket };
        var qualities = new[] { 1, 2, 3, 4, 5 };
        var now = _time.UtcNow;

        var quotes = await _store.GetQuotesAsync(server, itemIds, locations, qualities, cancellationToken)
            .ConfigureAwait(false);
        var byKey = quotes.ToDictionary(quote => quote.Key, StringComparer.Ordinal);

        var needsOrderbook = itemIds.Where(itemId => qualities.Any(quality =>
                !IsFresh(byKey.GetValueOrDefault(MarketQuote.KeyFor(itemId, Caerleon, quality)), now, snapshotMaxAge)
                || !IsFresh(byKey.GetValueOrDefault(MarketQuote.KeyFor(itemId, BlackMarket, quality)), now, snapshotMaxAge)))
            .ToArray();

        if (needsOrderbook.Length > 0)
        {
            var query = new AodpQuery { Locations = locations, Qualities = qualities };
            var books = await _client.GetOrderbooksAsync(needsOrderbook, query, cancellationToken).ConfigureAwait(false);
            var normals = await _store.GetNormalsAsync(server, cancellationToken).ConfigureAwait(false);
            foreach (var book in books)
            {
                var normal = normals.GetValueOrDefault(MarketQuote.KeyFor(book.ItemId, "", book.Quality))?.Normal ?? 0;
                var bestSell = book.Sell?.OrderBy(order => order.Price).FirstOrDefault();
                var bestBuy = book.Buy?.OrderByDescending(order => order.Price).FirstOrDefault();
                var city = string.IsNullOrWhiteSpace(book.City)
                    ? (bestSell is not null ? Caerleon : BlackMarket)
                    : book.City;
                // Orderbook orders are untrusted inputs: clean them before they can
                // reach FlipCalculator as a "free" instant flip.
                if (bestSell is not null && string.Equals(city, Caerleon, StringComparison.Ordinal))
                {
                    var ask = _cleaner.CleanAsk(bestSell.Price, normal, ParseDate(bestSell.UpdatedAt), now,
                        PriceKind.CityAsk).Value;
                    if (ask > 0)
                        byKey[MarketQuote.KeyFor(book.ItemId, city, book.Quality)] = new MarketQuote(
                            server, book.ItemId, city, book.Quality,
                            ask, ParseDate(bestSell.UpdatedAt), 0, null,
                            now, QuoteSource.Rest, (now + snapshotMaxAge).ToUnixTimeMilliseconds());
                }
                if (bestBuy is not null && string.Equals(city, BlackMarket, StringComparison.Ordinal))
                {
                    var bid = _cleaner.BlackMarket(bestBuy.Price, null, null, normal).Value;
                    if (bid > 0)
                        byKey[MarketQuote.KeyFor(book.ItemId, city, book.Quality)] = new MarketQuote(
                            server, book.ItemId, city, book.Quality,
                            0, null, bid, ParseDate(bestBuy.UpdatedAt),
                            now, QuoteSource.Rest, (now + snapshotMaxAge).ToUnixTimeMilliseconds());
                }
            }
        }

        var history = await HistoryStats.LoadAsync(_client, itemIds, locations, qualities, cancellationToken)
            .ConfigureAwait(false);
        var results = new List<FlipResult>();

        foreach (var itemId in itemIds)
        {
            if (!_catalog.Items.TryGetValue(itemId, out var item)) continue;
            var category = ProfileCategories.For(item.Category, item.Id);
            var tierCap = profile.TierCaps.GetValueOrDefault(category, options.DefaultTierCap);
            var enchantCap = profile.EnchantCaps.GetValueOrDefault(category, options.DefaultEnchantCap);

            foreach (var quality in qualities)
            {
                if (!byKey.TryGetValue(MarketQuote.KeyFor(itemId, Caerleon, quality), out var buyQuote)
                    || !byKey.TryGetValue(MarketQuote.KeyFor(itemId, BlackMarket, quality), out var sellQuote))
                    continue;

                history.TryGetValue(MarketQuote.KeyFor(itemId, Caerleon, quality), out var buyStats);
                history.TryGetValue(MarketQuote.KeyFor(itemId, BlackMarket, quality), out var sellStats);

                var input = new FlipInput
                {
                    ItemId = itemId,
                    BuyCity = Caerleon,
                    SellCity = BlackMarket,
                    Quality = quality,
                    BuyPrice = buyQuote.SellPriceMin,
                    SellPrice = sellQuote.BuyPriceMax,
                    BuyPriceAt = buyQuote.SellPriceMinAt,
                    SellPriceAt = sellQuote.BuyPriceMaxAt,
                    Volume7d = Math.Max(buyStats?.Volume ?? 0, sellStats?.Volume ?? 0),
                    Median7d = (buyStats?.Median ?? 0) > 0 ? buyStats!.Median : (sellStats?.Median ?? 0),
                    SellMedian7d = (sellStats?.Median ?? 0) > 0 ? sellStats!.Median : null,
                    Tier = item.Tier,
                    Enchantment = item.Enchantment,
                    Category = category,
                    Premium = profile.Premium,
                    TaxRate = profile.Premium ? Math.Min(account.DefaultTaxRate, 0.04) : account.DefaultTaxRate,
                    Gesture = ExitGesture.FillBuyOrder,
                    TimePerAction = timePerAction,
                    TierCap = tierCap,
                    EnchantCap = enchantCap,
                    Filters = options
                };
                results.Add(FlipCalculator.Calculate(input, now));
            }
        }

        return results.OrderByDescending(result => result.NetProfit).ToArray();
    }

    private static bool IsFresh(MarketQuote? quote, DateTimeOffset now, TimeSpan maxAge)
    {
        if (quote is null || quote.SellPriceMin <= 0 || quote.BuyPriceMax <= 0) return false;
        return quote.SellPriceMinAt is not null && quote.BuyPriceMaxAt is not null
               && now - quote.SellPriceMinAt.Value <= maxAge
               && now - quote.BuyPriceMaxAt.Value <= maxAge;
    }

    private static DateTimeOffset? ParseDate(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
}
