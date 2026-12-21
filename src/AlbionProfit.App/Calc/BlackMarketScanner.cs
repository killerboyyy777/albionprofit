using System.Globalization;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;

namespace AlbionProfit.App.Calc;

/// <summary>
/// City buy to Black Market instant sell. If the snapshot is old or missing, the
/// standing orders behind the quotes are fetched from the orderbook endpoint.
///
/// Sourced assumptions (pending in-game verification):
/// - BM buy orders sit well above the city normal, so the global 1.4× normal cap
///   truncates legitimate bids. Bids here use a dedicated, wider cap instead.
/// - The "Black Market pays 0% tax" folklore is unverified. The configured 4% (premium)
///   / 8% sales tax is applied unless <paramref name="taxRateOverride"/> says otherwise.
/// </summary>
public sealed class BlackMarketScanner
{
    private const string Caerleon = "Caerleon";
    private const string BlackMarket = "Black Market";

    /// <summary>Wider cap for BM bids; the global PriceCleaner cap is 1.4×.</summary>
    public const double BlackMarketCapMultiple = SourcedAssumptions.BlackMarketCapMultiple;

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
        CancellationToken cancellationToken = default,
        MarketChannelPair? channels = null,
        CityPair? cities = null,
        double? taxRateOverride = null)
    {
        var options = filters ?? new FlipFilterOptions();
        var effective = channels ?? MarketChannelPair.Default;
        var source = string.IsNullOrWhiteSpace(cities?.Buy) ? Caerleon : cities!.Buy;
        var target = string.IsNullOrWhiteSpace(cities?.Sell) ? BlackMarket : cities!.Sell;
        var locations = new[] { source, target };
        var qualities = new[] { 1, 2, 3, 4, 5 };
        var now = _time.UtcNow;
        // Documented configurable assumption: no override means the resolved account
        // sales tax, NOT the unverified 0% claim. An explicit override still goes through
        // the shared resolver so the 4% to 8% legal band applies in every module.
        var taxRate = TaxResolver.RateFor(profile.Premium, taxRateOverride ?? account.DefaultTaxRate);

        var quotes = await _store.GetQuotesAsync(server, itemIds, locations, qualities, cancellationToken)
            .ConfigureAwait(false);
        var byKey = quotes.ToDictionary(quote => quote.Key, StringComparer.Ordinal);

        var needsOrderbook = itemIds.Where(itemId => qualities.Any(quality =>
                !IsFresh(byKey.GetValueOrDefault(MarketQuote.KeyFor(itemId, source, quality)), now, snapshotMaxAge)
                || !IsFresh(byKey.GetValueOrDefault(MarketQuote.KeyFor(itemId, target, quality)), now, snapshotMaxAge)))
            .ToArray();

        var normals = await _store.GetNormalsAsync(server, cancellationToken).ConfigureAwait(false);
        if (needsOrderbook.Length > 0)
        {
            var query = new AodpQuery { Locations = locations, Qualities = qualities };
            var books = await _client.GetOrderbooksAsync(needsOrderbook, query, cancellationToken).ConfigureAwait(false);
            foreach (var book in books)
            {
                var normal = normals.GetValueOrDefault(MarketQuote.KeyFor(book.ItemId, "", book.Quality))?.Normal ?? 0;
                var bestSell = book.Sell?.OrderBy(order => order.Price).FirstOrDefault();
                var bestBuy = book.Buy?.OrderByDescending(order => order.Price).FirstOrDefault();
                var city = string.IsNullOrWhiteSpace(book.City)
                    ? (bestSell is not null ? source : target)
                    : book.City;
                // Orderbook orders are untrusted inputs: clean them before they can
                // reach FlipCalculator as a "free" instant flip.
                if (bestSell is not null && string.Equals(city, source, StringComparison.Ordinal))
                {
                    var ask = _cleaner.CleanAsk(bestSell.Price, normal, ParseDate(bestSell.UpdatedAt), now,
                        PriceKind.CityAsk).Value;
                    if (ask > 0)
                        byKey[MarketQuote.KeyFor(book.ItemId, city, book.Quality)] = new MarketQuote(
                            server, book.ItemId, city, book.Quality,
                            ask, ParseDate(bestSell.UpdatedAt), 0, null,
                            now, QuoteSource.Rest, (now + snapshotMaxAge).ToUnixTimeMilliseconds());
                }
                if (bestBuy is not null && string.Equals(city, target, StringComparison.Ordinal))
                {
                    // BM-specific cap instead of the 1.4× global normal cap.
                    var bid = CleanBid(bestBuy.Price, normal);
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
            if (item.Enchantment >= 4 || itemId.Contains("@4", StringComparison.Ordinal)) continue;
            var category = ProfileCategories.For(item.Category, item.Id);
            var tierCap = profile.TierCaps.GetValueOrDefault(category, options.DefaultTierCap);
            var enchantCap = profile.EnchantCaps.GetValueOrDefault(category, options.DefaultEnchantCap);

            foreach (var quality in qualities)
            {
                var normal = normals.GetValueOrDefault(MarketQuote.KeyFor(itemId, "", quality))?.Normal ?? 0;
                if (!byKey.TryGetValue(MarketQuote.KeyFor(itemId, source, quality), out var buyQuote)
                    || !byKey.TryGetValue(MarketQuote.KeyFor(itemId, target, quality), out var sellQuote))
                    continue;

                history.TryGetValue(MarketQuote.KeyFor(itemId, source, quality), out var buyStats);
                history.TryGetValue(MarketQuote.KeyFor(itemId, target, quality), out var sellStats);

                var buyPrice = ChannelPricing.PriceFor(effective.Buy, true,
                    buyQuote.SellPriceMin, buyQuote.BuyPriceMax);
                var sellPrice = ChannelPricing.PriceFor(effective.Sell, false,
                    sellQuote.SellPriceMin, sellQuote.BuyPriceMax);
                // A snapshot BM bid may already have been truncated by the global 1.4×
                // cap at write time; re-cap with the BM-specific multiple where possible.
                if (string.Equals(target, BlackMarket, StringComparison.Ordinal)
                    && effective.Sell == MarketChannel.Instant && sellQuote.BuyPriceMax > 0)
                    sellPrice = CleanBid(sellQuote.BuyPriceMax, normal);
                var buyAt = effective.Buy == MarketChannel.Instant
                    ? buyQuote.SellPriceMinAt : buyQuote.BuyPriceMaxAt;
                var sellAt = effective.Sell == MarketChannel.Instant
                    ? sellQuote.BuyPriceMaxAt : sellQuote.SellPriceMinAt;
                if (buyPrice <= 0 || sellPrice <= 0) continue;

                var buyFresh = Pick(buyQuote, buyPrice, buyAt, now, options.MaxPriceAge);
                var sellFresh = Pick(sellQuote, sellPrice, sellAt, now, options.MaxPriceAge);
                var live = string.Equals(buyFresh.Source, "live", StringComparison.Ordinal)
                           || string.Equals(sellFresh.Source, "live", StringComparison.Ordinal);

                var input = new FlipInput
                {
                    ItemId = itemId,
                    BuyCity = source,
                    SellCity = target,
                    Quality = quality,
                    BuyPrice = buyPrice,
                    SellPrice = sellPrice,
                    BuyPriceAt = buyFresh.AsOf,
                    SellPriceAt = sellFresh.AsOf,
                    PriceSource = live ? "live" : "snapshot",
                    Volume7d = Math.Max(buyStats?.Volume ?? 0, sellStats?.Volume ?? 0),
                    Median7d = (buyStats?.Median ?? 0) > 0 ? buyStats!.Median : (sellStats?.Median ?? 0),
                    SellMedian7d = (sellStats?.Median ?? 0) > 0 ? sellStats!.Median : null,
                    Tier = item.Tier,
                    Enchantment = item.Enchantment,
                    Category = category,
                    Premium = profile.Premium,
                    TaxRate = taxRate,
                    Gesture = effective.Sell == MarketChannel.Order
                        ? ExitGesture.PostSellOrder : ExitGesture.FillBuyOrder,
                    // A posted buy leg pays its own 2.5% setup fee, exactly as the
                    // Flipper scanner charges it. Without this the BM net was 25
                    // silver too high on a posted buy (840 instead of 815).
                    BuyChannel = effective.Buy,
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

    /// <summary>
    /// BM-specific replacement for the global 1.4× normal cap on bids. Snapshot quotes
    /// now survive the store's read cleaning with the same 2× rule, so this cap is no
    /// longer applied to an already-truncated value.
    /// </summary>
    private long CleanBid(long bid, long normal) =>
        bid <= 0 ? 0 : (long)_cleaner.BlackMarket(bid, null, null, normal).Value;

    private static FreshPrice Pick(MarketQuote quote, long price, DateTimeOffset? at,
        DateTimeOffset now, TimeSpan maxAge)
    {
        var live = quote.Source == QuoteSource.Live
            ? new FreshPrice(price, at, "live")
            : new FreshPrice(0, null, "live");
        var snapshot = new FreshPrice(price, at, "snapshot");
        return PriceFreshness.Pick(now, maxAge, live, snapshot);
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
