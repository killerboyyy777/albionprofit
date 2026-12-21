using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;

namespace AlbionProfit.App.Calc;

/// <summary>Builds city-to-city and city-to-Black-Market flips from the SQLite snapshot.</summary>
public sealed class FlipScanner
{
    private readonly IMarketQuoteStore _store;
    private readonly AodpClient _client;
    private readonly ItemCatalog _catalog;
    private readonly ITimeSource _time;

    public FlipScanner(IMarketQuoteStore store, AodpClient client, ItemCatalog catalog, ITimeSource time)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public async Task<IReadOnlyList<FlipResult>> ScanAsync(
        string server,
        IReadOnlyList<string> itemIds,
        IReadOnlyList<string> buyCities,
        IReadOnlyList<string> sellCities,
        AccountSettings account,
        CharacterProfile profile,
        ExitGesture gesture,
        TimeSpan timePerAction,
        FlipFilterOptions? filters = null,
        int topN = 100,
        CancellationToken cancellationToken = default,
        MarketChannelPair? channels = null)
    {
        var options = filters ?? new FlipFilterOptions();
        var effective = channels ?? new MarketChannelPair(
            MarketChannel.Instant,
            gesture == ExitGesture.PostSellOrder ? MarketChannel.Order : MarketChannel.Instant);
        var exitGesture = effective.Sell == MarketChannel.Order
            ? ExitGesture.PostSellOrder : ExitGesture.FillBuyOrder;

        var locations = buyCities.Concat(sellCities).Distinct(StringComparer.Ordinal).ToArray();
        // Quality 4 is a genuine tradeable quality and stays in the scan universe.
        var qualities = new[] { 1, 2, 3, 4, 5 };

        var quotes = await _store.GetQuotesAsync(server, itemIds, locations, qualities, cancellationToken)
            .ConfigureAwait(false);
        var byKey = quotes.ToDictionary(quote => quote.Key, StringComparer.Ordinal);

        var candidates = new List<Candidate>();
        foreach (var itemId in itemIds)
        {
            if (!_catalog.Items.TryGetValue(itemId, out var item)) continue;
            // @4 is not a real enchantment level; its quotes are unreliable. Sourced P2.
            if (item.Enchantment >= 4 || itemId.Contains("@4", StringComparison.Ordinal)) continue;
            var category = ProfileCategories.For(item.Category, item.Id);
            var tierCap = profile.TierCaps.GetValueOrDefault(category, options.DefaultTierCap);
            var enchantCap = profile.EnchantCaps.GetValueOrDefault(category, options.DefaultEnchantCap);

            foreach (var quality in qualities)
            {
                foreach (var buyCity in buyCities)
                {
                    if (!byKey.TryGetValue(MarketQuote.KeyFor(itemId, buyCity, quality), out var buyQuote)
                        || buyQuote.SellPriceMin <= 0 && buyQuote.BuyPriceMax <= 0)
                        continue;

                    foreach (var sellCity in sellCities)
                    {
                        if (!byKey.TryGetValue(MarketQuote.KeyFor(itemId, sellCity, quality), out var sellQuote))
                            continue;

                        var buyPrice = ChannelPricing.PriceFor(effective.Buy, true,
                            buyQuote.SellPriceMin, buyQuote.BuyPriceMax);
                        var sellPrice = ChannelPricing.PriceFor(effective.Sell, false,
                            sellQuote.SellPriceMin, sellQuote.BuyPriceMax);
                        var buyAt = effective.Buy == MarketChannel.Instant
                            ? buyQuote.SellPriceMinAt : buyQuote.BuyPriceMaxAt;
                        var sellAt = effective.Sell == MarketChannel.Instant
                            ? sellQuote.BuyPriceMaxAt : sellQuote.SellPriceMinAt;
                        if (buyPrice <= 0 || sellPrice <= 0) continue;

                        candidates.Add(new Candidate(
                            itemId, buyCity, sellCity, quality,
                            buyQuote, sellQuote, buyPrice, sellPrice,
                            buyAt, sellAt,
                            item.Tier, item.Enchantment, category,
                            tierCap, enchantCap,
                            sellPrice - buyPrice));
                    }
                }
            }
        }

        var top = candidates.OrderByDescending(candidate => candidate.RawProfit).Take(topN).ToArray();
        var history = await HistoryStats.LoadAsync(
            _client, top.Select(candidate => candidate.ItemId).Distinct(StringComparer.Ordinal).ToArray(),
            locations, qualities, cancellationToken).ConfigureAwait(false);

        var now = _time.UtcNow;
        var results = new List<FlipResult>(top.Length);
        foreach (var candidate in top)
        {
            history.TryGetValue(MarketQuote.KeyFor(candidate.ItemId, candidate.BuyCity, candidate.Quality),
                out var buyStats);
            history.TryGetValue(MarketQuote.KeyFor(candidate.ItemId, candidate.SellCity, candidate.Quality),
                out var sellStats);

            var buyFresh = Pick(candidate.BuyQuote, candidate.BuyPrice, candidate.BuyAt, now, options.MaxPriceAge);
            var sellFresh = Pick(candidate.SellQuote, candidate.SellPrice, candidate.SellAt, now, options.MaxPriceAge);
            var live = string.Equals(buyFresh.Source, "live", StringComparison.Ordinal)
                       || string.Equals(sellFresh.Source, "live", StringComparison.Ordinal);

            var input = new FlipInput
            {
                ItemId = candidate.ItemId,
                BuyCity = candidate.BuyCity,
                SellCity = candidate.SellCity,
                Quality = candidate.Quality,
                BuyPrice = candidate.BuyPrice,
                SellPrice = candidate.SellPrice,
                BuyPriceAt = buyFresh.AsOf,
                SellPriceAt = sellFresh.AsOf,
                PriceSource = live ? "live" : "snapshot",
                Volume7d = Math.Max(buyStats?.Volume ?? 0, sellStats?.Volume ?? 0),
                Median7d = (buyStats?.Median ?? 0) > 0 ? buyStats!.Median : (sellStats?.Median ?? 0),
                SellMedian7d = (sellStats?.Median ?? 0) > 0 ? sellStats!.Median : null,
                Tier = candidate.Tier,
                Enchantment = candidate.Enchantment,
                Category = candidate.Category,
                Premium = profile.Premium,
                TaxRate = profile.Premium ? Math.Min(account.DefaultTaxRate, 0.04) : account.DefaultTaxRate,
                Gesture = exitGesture,
                BuyChannel = effective.Buy,
                TimePerAction = timePerAction,
                TierCap = candidate.TierCap,
                EnchantCap = candidate.EnchantCap,
                Filters = options
            };
            results.Add(FlipCalculator.Calculate(input, now));
        }

        return results.OrderByDescending(result => result.NetProfit).ToArray();
    }

    /// <summary>
    /// A captured order wins while it is inside the freshness window; otherwise the
    /// cached snapshot is used and the result carries the age for the status line.
    /// </summary>
    private static FreshPrice Pick(MarketQuote quote, long price, DateTimeOffset? at,
        DateTimeOffset now, TimeSpan maxAge)
    {
        var live = quote.Source == QuoteSource.Live
            ? new FreshPrice(price, at, "live")
            : new FreshPrice(0, null, "live");
        var snapshot = new FreshPrice(price, at, "snapshot");
        return PriceFreshness.Pick(now, maxAge, live, snapshot);
    }

    private sealed record Candidate(
        string ItemId,
        string BuyCity,
        string SellCity,
        int Quality,
        MarketQuote BuyQuote,
        MarketQuote SellQuote,
        long BuyPrice,
        long SellPrice,
        DateTimeOffset? BuyAt,
        DateTimeOffset? SellAt,
        int Tier,
        int Enchantment,
        string Category,
        int TierCap,
        int EnchantCap,
        double RawProfit);
}
