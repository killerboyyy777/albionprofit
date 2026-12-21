using AlbionProfit.App.Capture;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.Calc;

/// <summary>Turns each module's results into the common opportunity shape.</summary>
public sealed class OpportunityCollector
{
    /// <summary>The Transport tab's "rank every target" sentinel, not a real city.</summary>
    private const string AllTargets = "All (ranked)";

    public async Task<IReadOnlyList<Opportunity>> CollectAsync(CancellationToken cancellationToken = default)
    {
        var opportunities = new List<Opportunity>();
        var now = DateTimeOffset.UtcNow;
        var ids = PricedIds(AppServices.CurrentHotSet, AppServices.WatchlistHotIds);
        if (ids.Length == 0) return opportunities;

        var account = AppServices.Account;
        var profile = AppServices.ActiveCharacter ?? new CharacterProfile();
        var server = account.Server;
        var time = AppServices.TimePerFlip;

        await AddFlipsAsync(opportunities, now, ids, account, profile, server, time, cancellationToken).ConfigureAwait(false);
        await AddCraftsAsync(opportunities, now, account, profile, server, time, cancellationToken).ConfigureAwait(false);
        await AddEnchantsAsync(opportunities, now, account, profile, server, time, cancellationToken).ConfigureAwait(false);
        await AddLabourersAsync(opportunities, now, account, cancellationToken).ConfigureAwait(false);
        await AddIslandAsync(opportunities, now, account, profile, server, cancellationToken).ConfigureAwait(false);
        await AddTransportAsync(opportunities, now, ids, account, profile, server, cancellationToken).ConfigureAwait(false);
        return opportunities;
    }

    /// <summary>
    /// The ids the collector prices: the hot set's top 20 UNION every watchlist id.
    /// The union is deliberate. A watched item beyond rank 20 must still be priced so
    /// its watchlist rule can raise an alert and the opportunity can reach Dashboard
    /// and Optimizer, regardless of how the hot set happens to be ordered.
    /// </summary>
    internal static string[] PricedIds(IReadOnlyList<string> hotSet, IReadOnlyList<string> watchlistIds) =>
        hotSet.Take(20).Concat(watchlistIds).Distinct(StringComparer.Ordinal).ToArray();

    private static void Add(
        List<Opportunity> target, string module, string kind, string item, string destination,
        double profit, double roi, double silverPerHour, double risk, double effort,
        DateTimeOffset now, double confidence,
        long requiredSilver = 0, IReadOnlyList<string>? requiredMaterials = null,
        IReadOnlyDictionary<string, long>? requiredMaterialQuantities = null,
        double requiredWeight = 0, int requiredIslandSize = 0, int requiredLaborerSlots = 0,
        string origin = "", int quality = 1,
        double? actualProfit = null, string? profitBasis = null, string? targetLabel = null)
    {
        if (profit <= 0) return;
        target.Add(new Opportunity(module, kind, item, destination, profit, roi, silverPerHour,
            risk, effort, now, confidence, requiredSilver, requiredMaterials, requiredWeight,
            requiredIslandSize, requiredLaborerSlots, quality, origin, requiredMaterialQuantities,
            actualProfit, profitBasis, targetLabel));
    }

    /// <summary>
    /// Real buys and sells give an actual cost basis next to the live estimate. This is
    /// the flip/enchant meaning of "actual": sell minus buy with no fees. The shared
    /// <see cref="ActualProfitBasis"/> helper supplies both the figure and its label.
    /// </summary>
    public static async Task<(double? Profit, string? Basis)> LookupActualAsync(
        string character, string itemId, CancellationToken ct = default)
    {
        var basis = await LookupBasisAsync(character, itemId, ct).ConfigureAwait(false);
        var line = ActualProfitBasis.Trades(basis);
        return line is null ? (null, null) : ((double?) line.Profit, line.Basis);
    }

    /// <summary>Weighted real-trade prices for one item, or an empty basis when unavailable.</summary>
    public static async Task<ActualBasis> LookupBasisAsync(
        string character, string itemId, CancellationToken ct = default)
    {
        try
        {
            var store = AppServices.ActualTrades;
            if (store is null || string.IsNullOrWhiteSpace(character) || string.IsNullOrWhiteSpace(itemId))
                return new ActualBasis(null, null, 0, 0);
            var trades = await store.ListAsync(character, itemId, ct).ConfigureAwait(false);
            return ActualCostBasis.From(trades);
        }
        catch (Exception exception)
        {
            CaptureLog.WriteWarn(typeof(OpportunityCollector), $"Actual basis {itemId}: {exception.Message}");
            return new ActualBasis(null, null, 0, 0);
        }
    }

    private static Dictionary<string, long> Slice(IReadOnlyDictionary<string, long> source,
        IEnumerable<string> keys)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var key in keys)
            if (source.TryGetValue(key, out var value)) result[key] = value;
        return result;
    }

    /// <summary>Material and exit prices a craft actually trades at on its configured legs.</summary>
    public sealed record CraftLegPrices(
        IReadOnlyDictionary<string, long> Materials, long Exit, long Bm);

    /// <summary>
    /// Price the craft's inputs at the buy city/channel and its exits at the sell
    /// city/channel, matching the Crafting tab. A posted buy uses bids, an instant buy
    /// uses asks; a posted sell competes with asks, an instant sell fills bids. The
    /// Black Market has no posted orders, so its exit is always a standing bid.
    /// </summary>
    public static CraftLegPrices PriceCraft(
        IReadOnlyList<string> materials, string outputId,
        IReadOnlyDictionary<string, long> buyAsks, IReadOnlyDictionary<string, long> buyBids,
        IReadOnlyDictionary<string, long> sellAsks, IReadOnlyDictionary<string, long> sellBids,
        IReadOnlyDictionary<string, long> bmBids, MarketChannelPair channels)
    {
        var priced = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var id in materials.Distinct(StringComparer.Ordinal))
            priced[id] = ChannelPricing.PriceFor(channels.Buy, true,
                buyAsks.GetValueOrDefault(id), buyBids.GetValueOrDefault(id));
        var exit = ChannelPricing.PriceFor(channels.Sell, false,
            sellAsks.GetValueOrDefault(outputId), sellBids.GetValueOrDefault(outputId));
        return new CraftLegPrices(priced, exit, bmBids.GetValueOrDefault(outputId));
    }

    /// <summary>Inputs at the buy leg, every output at the sell leg, exactly as the Island tab builds them.</summary>
    public sealed record IslandTradePrices(
        IReadOnlyDictionary<string, long> Prices, IReadOnlyDictionary<string, long> SellPrices);

    /// <summary>
    /// Mirror <c>IslandViewModel.LoadTradePricesAsync</c>: inputs (seed/baby ids) are
    /// priced on the buy city/channel, every other id - grown animals, eggs/milk, meat
    /// and earthworms - on the sell city/channel. Earthworms get the documented Europe
    /// fallback when neither leg has a usable quote, so the byproduct is never silently
    /// valued at zero or at the buy ask.
    /// </summary>
    public static IslandTradePrices PriceIslandLegs(
        IReadOnlyDictionary<string, long> buyAsks, IReadOnlyDictionary<string, long> buyBids,
        IReadOnlyDictionary<string, long> sellAsks, IReadOnlyDictionary<string, long> sellBids,
        IEnumerable<string> inputIds, IEnumerable<string> outputIds, MarketChannelPair channels)
    {
        var inputs = inputIds.Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var prices = new Dictionary<string, long>(StringComparer.Ordinal);
        var sellPrices = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var id in inputs.Concat(outputIds).Distinct(StringComparer.Ordinal))
        {
            var sellPrice = ChannelPricing.PriceFor(channels.Sell, false,
                sellAsks.GetValueOrDefault(id), sellBids.GetValueOrDefault(id));
            sellPrices[id] = sellPrice;
            prices[id] = inputs.Contains(id)
                ? ChannelPricing.PriceFor(channels.Buy, true,
                    buyAsks.GetValueOrDefault(id), buyBids.GetValueOrDefault(id))
                : sellPrice;
        }
        var worm = IslandCatalog.EarthwormItemId;
        if (prices.TryGetValue(worm, out var wormPrice) && wormPrice <= 0)
        {
            prices[worm] = IslandCatalog.EarthwormPriceDefaultEurope;
            sellPrices[worm] = IslandCatalog.EarthwormPriceDefaultEurope;
        }
        return new IslandTradePrices(prices, sellPrices);
    }

    /// <summary>
    /// The Island tab's Premium rule: the active character wins, the account is only a
    /// fallback. Pure helpers are also called headlessly before ProfileState is loaded,
    /// so those callers fall back to the account flag rather than dereferencing null.
    /// </summary>
    private static bool ActivePremium(AccountSettings account) =>
        AppServices.ProfileState is null
            ? account.Premium
            : AppServices.ActiveCharacter?.Premium ?? account.Premium;

    /// <summary>
    /// Island inputs come from the profile the same way the Island tab reads them:
    /// host city and trade channels through TradePreferences, spec/plots/focus from the
    /// character, with the tab's defaults when a value is unset. Offspring are sold at
    /// the sell-side prices supplied by the collector, not at the buy-leg ask. Premium
    /// is resolved per character first (the tab's rule), and the persisted
    /// Premium-doubles-earthworms toggle flows through from the caller.
    /// </summary>
    public static IslandInput IslandInputFor(string activityId, CharacterProfile profile,
        AccountSettings account, IReadOnlyDictionary<string, long> prices,
        IReadOnlyDictionary<string, long> sellBids, bool premiumDoublesEarthworms = false)
    {
        var islandCity = string.IsNullOrWhiteSpace(profile.City) ? "Bridgewatch" : profile.City;
        var cities = TradePreferences.IslandCities(profile, "Island", islandCity);
        var channels = TradePreferences.Channels(profile, account, "Island");
        var plots = profile.IslandSize > 0 ? profile.IslandSize : 1;
        var focus = profile.FocusPool > 0 ? profile.FocusPool : 30_000;
        return new IslandInput(
            activityId, cities.Buy, true,
            profile.SpecLevels.GetValueOrDefault("island", 0), plots, focus, prices,
            IslandCity: islandCity,
            PostSell: channels.Sell == MarketChannel.Order,
            BuyChannel: channels.Buy, SellChannel: channels.Sell,
            Premium: ActivePremium(account),
            PremiumDoublesEarthworms: premiumDoublesEarthworms,
            SellPrices: sellBids);
    }

    /// <summary>
    /// One haul, with the real dataset weight per unit instead of a guessed 1 kg.
    /// The buy/sell cities, the module's channel overrides and the trip time/risk weight
    /// all come from the character, so the optimizer prices the route the Transport tab
    /// shows instead of a hard-coded Bridgewatch/Black Market 1 h haul. The full
    /// overload lets callers supply an explicit route and tax rate.
    /// </summary>
    public static TransportResult EvaluateTransport(string id, long buyPrice, long sellPrice,
        CharacterProfile profile, bool premium, double kgPerUnit)
    {
        var cities = TradePreferences.Cities(profile, "Transport");
        var channels = profile.CalculatorChannels.GetValueOrDefault("Transport", MarketChannelPair.Default);
        var toCity = string.IsNullOrWhiteSpace(cities.Sell) || cities.Sell == AllTargets
            ? "Black Market" : cities.Sell;
        return EvaluateTransport(id, buyPrice, sellPrice, profile, premium, kgPerUnit,
            string.IsNullOrWhiteSpace(cities.Buy) ? "Bridgewatch" : cities.Buy, toCity,
            channels, TimeSpan.FromHours(Math.Max(0.01, profile.TripHours)), profile.RiskWeight);
    }

    /// <summary>Evaluate one haul on the same route, channels, trip time and risk as the tab.</summary>
    public static TransportResult EvaluateTransport(string id, long buyPrice, long sellPrice,
        CharacterProfile profile, bool premium, double kgPerUnit,
        string fromCity, string toCity, MarketChannelPair channels, TimeSpan tripTime,
        double riskWeight, double? taxRate = null) =>
        TransportCalculator.Calculate(new TransportRoute(
            fromCity, toCity, id, buyPrice, sellPrice, kgPerUnit,
            profile.CarryWeight, profile.Budget, premium,
            channels.Sell == MarketChannel.Order, tripTime, riskWeight,
            BuyChannel: channels.Buy, SellChannel: channels.Sell, TaxRate: taxRate));

    private static CraftInput CraftInputFor(string id, IReadOnlyDictionary<string, long> prices,
        AccountSettings account, string city) => new()
    {
        ItemId = id, Specialty = true, Focus = false, FeePer100Nutrition = 8,
        Premium = AppServices.Premium, TaxRate = TaxResolver.RateFor(AppServices.Premium, account.DefaultTaxRate),
        // The optimizer uses the same per-calculator buy/sell channels as the tab.
        Channels = TradePreferences.Channels(
            AppServices.ActiveCharacter ?? new CharacterProfile(), account, "Crafting"),
        MaterialPrices = prices,
        // The buy city drives specialty and per-city journal prices, as in the tab.
        City = city, JournalCity = city
        // DailyBonus is intentionally left at 0: the 10/20% bonus is an explicit
        // per-craft override, not an automatic add (sourced correction 12).
    };

    private async Task AddFlipsAsync(List<Opportunity> target, DateTimeOffset now, string[] ids,
        AccountSettings account, CharacterProfile profile, string server, TimeSpan time, CancellationToken ct)
    {
        var character = AppServices.Sessions?.CurrentCharacter ?? "";
        var flipChannels = TradePreferences.Channels(profile, account, "Flipper");
        var flipCities = TradePreferences.Cities(profile, "Flipper");
        if (!profile.CalculatorCities.ContainsKey("Flipper"))
            flipCities = new CityPair("Bridgewatch", "Black Market");
        try
        {
            var flips = await AppServices.Flipper.ScanAsync(server, ids,
                [flipCities.Buy], [flipCities.Sell], account, profile,
                flipChannels.Sell == MarketChannel.Order ? ExitGesture.PostSellOrder : ExitGesture.FillBuyOrder,
                time, AppServices.FlipFilters, 10, ct, flipChannels).ConfigureAwait(false);
            foreach (var flip in flips.Where(flip => flip.IsAllowed))
            {
                var (actual, basis) = await LookupActualAsync(character, flip.ItemId, ct).ConfigureAwait(false);
                // Watch rules match rule.City against Origin/Target, so Target must be
                // the real sell city (e.g. "Black Market"), not the "A → B" route text.
                // The route stays available as a display label for views/alerts.
                Add(target, "Flipper", "city-flip", flip.ItemId, flip.SellCity, flip.NetProfit,
                    flip.RoiPercent, flip.SilverPerHour, 1, 2, now, 0.85,
                    requiredSilver: (long) Math.Max(0, flip.BuyPrice),
                    origin: flip.BuyCity, quality: flip.Quality,
                    actualProfit: actual, profitBasis: basis, targetLabel: flip.Route);
            }
        }
        catch (Exception exception)
        {
            CaptureLog.WriteWarn(typeof(OpportunityCollector), $"Flipper: {exception.Message}");
        }

        var bmChannels = TradePreferences.Channels(profile, account, "Black Market");
        var bmCities = TradePreferences.Cities(profile, "Black Market");
        if (!profile.CalculatorCities.ContainsKey("Black Market"))
            bmCities = new CityPair("Caerleon", "Black Market");
        try
        {
            var instant = await AppServices.BlackMarket.ScanAsync(server, ids, account, profile,
                time, TimeSpan.FromMinutes(10), AppServices.FlipFilters, ct,
                bmChannels, bmCities).ConfigureAwait(false);
            foreach (var flip in instant.Where(flip => flip.IsAllowed))
            {
                var (actual, basis) = await LookupActualAsync(character, flip.ItemId, ct).ConfigureAwait(false);
                Add(target, "Black Market", "instant-flip", flip.ItemId, "Black Market",
                    flip.NetProfit, flip.RoiPercent, flip.SilverPerHour, 2, 1, now, 0.8,
                    requiredSilver: (long) Math.Max(0, flip.BuyPrice),
                    origin: flip.BuyCity, quality: flip.Quality,
                    actualProfit: actual, profitBasis: basis);
            }
        }
        catch (Exception exception)
        {
            CaptureLog.WriteWarn(typeof(OpportunityCollector), $"Black Market: {exception.Message}");
        }
    }

    private async Task AddCraftsAsync(List<Opportunity> target, DateTimeOffset now,
        AccountSettings account, CharacterProfile profile, string server, TimeSpan time, CancellationToken ct)
    {
        // The optimizer must price the same legs as the Crafting tab: inputs at the
        // configured buy city/channel, the exit at the configured sell city/channel.
        var cities = TradePreferences.Cities(profile, "Crafting");
        var channels = TradePreferences.Channels(profile, account, "Crafting");
        var city = string.IsNullOrWhiteSpace(cities.Buy) ? profile.City : cities.Buy;
        var sellCity = string.IsNullOrWhiteSpace(cities.Sell) ? city : cities.Sell;
        var samples = AppServices.CraftCatalog.Recipes.Keys.Take(5).ToArray();
        var trees = samples.ToDictionary(id => id,
            id => AppServices.CraftCatalog.ResolveTree(id), StringComparer.Ordinal);
        var allIds = trees.Values.SelectMany(lines => lines.Select(line => line.Id))
            .Concat(samples).Distinct(StringComparer.Ordinal).ToArray();
        // One market read per side of the book, sliced per recipe below.
        var buyAsks = await SnapshotPrices.LoadAsync(AppServices.Market, server, allIds, city, ct)
            .ConfigureAwait(true);
        var buyBids = await SnapshotPrices.BuyOrdersAsync(AppServices.Market, server, allIds, city, ct)
            .ConfigureAwait(true);
        var sellAsks = await SnapshotPrices.LoadAsync(AppServices.Market, server, samples, sellCity, ct)
            .ConfigureAwait(true);
        var sellBids = await SnapshotPrices.BuyOrdersAsync(AppServices.Market, server, samples, sellCity, ct)
            .ConfigureAwait(true);
        var bmBids = await SnapshotPrices.BuyOrdersAsync(
            AppServices.Market, server, samples, "Black Market", ct).ConfigureAwait(true);
        var character = AppServices.Sessions?.CurrentCharacter ?? profile.Name;
        var taxRate = TaxResolver.RateFor(AppServices.Premium, account.DefaultTaxRate);
        foreach (var id in samples)
        {
            try
            {
                var lines = trees[id];
                var materials = lines.Select(line => line.Id).Distinct().ToArray();
                var quantities = lines.GroupBy(line => line.Id)
                    .ToDictionary(group => group.Key, group => group.Sum(line => line.Count), StringComparer.Ordinal);
                var legs = PriceCraft(materials, id, buyAsks, buyBids, sellAsks, sellBids, bmBids, channels);
                var prices = legs.Materials;
                var input = CraftInputFor(id, prices, account, city)
                    with { BmBuyPrice = legs.Bm, CitySellPrice = legs.Exit };
                var craft = CraftingCalculator.Calculate(input, AppServices.CraftCatalog);
                if (craft.MissingMaterial is not null) continue; // never rank an incomplete cost
                var channel = BestChannel.Pick((long)Math.Max(0, craft.CostPerUnit), legs.Bm,
                    legs.Exit, taxRate, channels.Sell);
                var actual = ActualProfitBasis.Craft(
                    await LookupBasisAsync(character, id, ct).ConfigureAwait(false), craft.CostPerUnit);
                Add(target, "Crafting", "craft", id, channel.Name, channel.NetProfit,
                    craft.CostPerUnit > 0 ? channel.NetProfit / craft.CostPerUnit * 100 : 0,
                    channel.NetProfit / Math.Max(time.TotalHours, 0.01), 1, 3, now, craft.FeeKnown ? 0.9 : 0.6,
                    requiredSilver: (long) Math.Max(0, craft.TotalSilverCost), requiredMaterials: materials,
                    requiredMaterialQuantities: quantities,
                    actualProfit: actual?.Profit, profitBasis: actual?.Basis);
            }
            catch (Exception exception)
            {
                CaptureLog.WriteWarn(typeof(OpportunityCollector), $"Crafting {id}: {exception.Message}");
            }
        }
    }

    private async Task AddEnchantsAsync(List<Opportunity> target, DateTimeOffset now,
        AccountSettings account, CharacterProfile profile, string server, TimeSpan time, CancellationToken ct)
    {
        var bases = AppServices.CraftCatalog.EnchantRequirements.Keys
            .Where(key => key.Contains('@', StringComparison.Ordinal))
            .Select(key => key.Split('@')[0]).Distinct().Take(5).ToArray();
        var requirementIds = AppServices.CraftCatalog.EnchantRequirements.Values
            .Select(requirement => requirement.ResourceId).ToArray();
        var allPriceIds = bases
            .SelectMany(id => Enumerable.Range(0, 4).Select(level => level == 0 ? id : $"{id}@{level}"))
            .Concat(requirementIds).Distinct(StringComparer.Ordinal).ToArray();
        // Per-calculator source/target cities and channels from the active character.
        var cities = TradePreferences.Cities(profile, "Enchanting");
        var channels = TradePreferences.Channels(profile, account, "Enchanting");
        var options = new EnchantTradeOptions(channels.Buy, channels.Sell);
        var allPrices = await SnapshotPrices.LoadAsync(AppServices.Market, server, allPriceIds, cities.Buy, ct)
            .ConfigureAwait(true);
        var targetPrices = await SnapshotPrices.LoadAsync(AppServices.Market, server, allPriceIds, cities.Sell, ct)
            .ConfigureAwait(true);
        var character = AppServices.Sessions?.CurrentCharacter ?? "";
        foreach (var id in bases)
        {
            try
            {
                var priceIds = Enumerable.Range(0, 4).Select(level => level == 0 ? id : $"{id}@{level}")
                    .Concat(requirementIds).Distinct(StringComparer.Ordinal).ToArray();
                // Base/resource costs come from the source city; the enchanted exit
                // price comes from the target city (a posted ask for the Order channel).
                var prices = Slice(allPrices, priceIds);
                foreach (var key in priceIds.Where(key => key.Contains('@', StringComparison.Ordinal)))
                    if (targetPrices.TryGetValue(key, out var exitPrice)) prices[key] = exitPrice;
                var chain = EnchantCalculator.CalculateChain(id, prices, AppServices.CraftCatalog,
                    AppServices.Premium, TaxResolver.RateFor(AppServices.Premium, account.DefaultTaxRate), options);
                if (!chain.AllPricesKnown) continue; // incomplete chains must not reach the optimizer
                var requirements = chain.Steps
                    .Where(step => step.ResourceId.Length > 0 && step.ResourceCount > 0)
                    .GroupBy(step => step.ResourceId, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Sum(step => step.ResourceCount),
                        StringComparer.Ordinal);
                var (actual, basis) = await LookupActualAsync(character, id, ct).ConfigureAwait(false);
                Add(target, "Enchanting", "enchant-chain", id, "@3", chain.TotalProfit,
                    chain.TotalCost > 0 ? chain.TotalProfit / chain.TotalCost * 100 : 0,
                    chain.TotalProfit / Math.Max(time.TotalHours, 0.01), 2, 3, now, 0.7,
                    requiredSilver: (long) Math.Max(0, chain.TotalCost), requiredMaterialQuantities: requirements,
                    actualProfit: actual, profitBasis: basis);
            }
            catch (Exception exception)
            {
                CaptureLog.WriteWarn(typeof(OpportunityCollector), $"Enchanting {id}: {exception.Message}");
            }
        }
    }

    private Task AddLabourersAsync(List<Opportunity> target, DateTimeOffset now,
        AccountSettings account, CancellationToken ct)
    {
        foreach (var branch in AppServices.CraftCatalog.JournalBranchIds.Values)
        {
            try
            {
                var result = LaborerCalculator.Calculate(new LaborerInput(
                    branch, 4, 500, 4, 2, 100, "Bridgewatch",
                    Premium: AppServices.Premium, AccountTaxRate: account.DefaultTaxRate),
                    AppServices.CraftCatalog);
                Add(target, "Laborers", "journals", branch, "journals", result.TotalProfit,
                    result.EmptyPrice > 0 ? result.TotalProfit / (result.EmptyPrice * result.BooksPerDay) * 100 : 0,
                    result.TotalProfit / 24d, 1, 2, now, result.PricesKnown ? 0.85 : 0.5,
                    requiredSilver: (long) Math.Max(0, result.EmptyPrice * result.BooksPerDay),
                    requiredLaborerSlots: 4);
            }
            catch (Exception exception)
            {
                CaptureLog.WriteWarn(typeof(OpportunityCollector), $"Laborers {branch}: {exception.Message}");
            }
        }
        return Task.CompletedTask;
    }

    private async Task AddIslandAsync(List<Opportunity> target, DateTimeOffset now,
        AccountSettings account, CharacterProfile profile, string server, CancellationToken ct)
    {
        var inputIds = IslandCatalog.Activities.Select(activity => activity.Id)
            .Distinct(StringComparer.Ordinal).ToArray();
        // Grown animals, eggs/milk, meat and earthworms are separate sale legs; include
        // every output id or their revenue is always zero in the optimizer's results.
        var outputIds = IslandCatalog.Activities
            .SelectMany(activity => new[] { activity.OutputId, activity.ProductItemId, activity.MeatItemId })
            .Append(IslandCatalog.EarthwormItemId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal).ToArray();
        var ids = inputIds.Concat(outputIds).Distinct(StringComparer.Ordinal).ToArray();
        var islandCity = string.IsNullOrWhiteSpace(profile.City) ? "Bridgewatch" : profile.City;
        var cities = TradePreferences.IslandCities(profile, "Island", islandCity);
        var channels = TradePreferences.Channels(profile, account, "Island");
        var buyAsks = await SnapshotPrices.LoadAsync(AppServices.Market, server, ids, cities.Buy, ct)
            .ConfigureAwait(true);
        var buyBids = await SnapshotPrices.BuyOrdersAsync(AppServices.Market, server, ids, cities.Buy, ct)
            .ConfigureAwait(true);
        var sellAsks = await SnapshotPrices.LoadAsync(AppServices.Market, server, ids, cities.Sell, ct)
            .ConfigureAwait(true);
        var sellBids = await SnapshotPrices.BuyOrdersAsync(AppServices.Market, server, ids, cities.Sell, ct)
            .ConfigureAwait(true);
        // Build both legs the way the Island tab does: inputs at the buy price, every
        // output (including offspring) at the sell price, earthworms with the Europe default.
        var legs = PriceIslandLegs(buyAsks, buyBids, sellAsks, sellBids, inputIds, outputIds, channels);
        foreach (var activity in IslandCatalog.Activities)
        {
            try
            {
                // The tab's Premium-doubles-earthworms switch is persisted on the
                // character; pass that value so the optimizer and the tab value
                // byproduct revenue the same way.
                var input = IslandInputFor(activity.Id, profile, account, legs.Prices, legs.SellPrices,
                    premiumDoublesEarthworms: profile.PremiumDoublesEarthworms);
                var result = IslandCalculator.Calculate(input);
                Add(target, "Island", activity.IsPasture ? "pasture" : "plot", activity.Id, activity.OutputId,
                    result.TotalIslandProfit, result.SeedCost > 0 ? result.ProfitPerDay / result.SeedCost * 100 : 0,
                    result.ProfitPerDay / 24d, 1, activity.IsPasture ? 4 : 2, now,
                    result.PricesKnown ? 0.8 : 0.4,
                    requiredSilver: (long) Math.Max(0, result.SeedCost), requiredIslandSize: input.Plots);
            }
            catch (Exception exception)
            {
                CaptureLog.WriteWarn(typeof(OpportunityCollector), $"Island {activity.Id}: {exception.Message}");
            }
        }
    }

    private async Task AddTransportAsync(List<Opportunity> target, DateTimeOffset now, string[] ids,
        AccountSettings account, CharacterProfile profile, string server, CancellationToken ct)
    {
        var targets = ids.Take(5).ToArray();
        // The optimizer's haul starts where the Transport tab's does: the character's
        // Transport buy city, never a hard-coded Bridgewatch.
        var cities = TradePreferences.Cities(profile, "Transport");
        var fromCity = string.IsNullOrWhiteSpace(cities.Buy) ? "Bridgewatch" : cities.Buy;
        // The sell city is already a per-character Transport preference. "All (ranked)"
        // is the tab's multi-target sentinel; the optimizer needs one real exit.
        var toCity = string.IsNullOrWhiteSpace(cities.Sell) || cities.Sell == AllTargets
            ? "Black Market" : cities.Sell;
        var isBlackMarket = string.Equals(toCity, "Black Market", StringComparison.Ordinal);
        var channels = TradePreferences.Channels(profile, account, "Transport");
        var pricesByItem = await SnapshotPrices.LoadAsync(
            AppServices.Market, server, targets, fromCity, ct).ConfigureAwait(true);
        var bidsByItem = await SnapshotPrices.BuyOrdersAsync(
            AppServices.Market, server, targets, fromCity, ct).ConfigureAwait(true);
        // Black Market has no posted orders: fill its standing buy order. A normal
        // city uses the same sell-channel pricing the Transport tab uses.
        var sellBids = await SnapshotPrices.BuyOrdersAsync(
            AppServices.Market, server, targets, toCity, ct).ConfigureAwait(true);
        var sellAsks = isBlackMarket
            ? new Dictionary<string, long>(StringComparer.Ordinal)
            : await SnapshotPrices.LoadAsync(
                AppServices.Market, server, targets, toCity, ct).ConfigureAwait(true);
        var character = AppServices.Sessions?.CurrentCharacter ?? profile.Name;
        var premium = AppServices.Premium;
        var taxRate = TaxResolver.RateFor(premium, account.DefaultTaxRate);
        foreach (var id in targets)
        {
            try
            {
                var sell = isBlackMarket
                    ? sellBids.GetValueOrDefault(id)
                    : ChannelPricing.PriceFor(channels.Sell, false,
                        sellAsks.GetValueOrDefault(id), sellBids.GetValueOrDefault(id));
                var basis = await LookupBasisAsync(character, id, ct).ConfigureAwait(false);
                // A recorded real buy prices the haul; otherwise use the buy leg the tab
                // selected (ask when instant, bid when posting a buy order).
                var buy = basis.HasBuy
                    ? (long) Math.Round(basis.BuyPrice!.Value, MidpointRounding.AwayFromZero)
                    : ChannelPricing.PriceFor(channels.Buy, true,
                        pricesByItem.GetValueOrDefault(id), bidsByItem.GetValueOrDefault(id));
                var result = EvaluateTransport(id, buy, sell, profile, premium, ItemWeights.KgPerUnit(id),
                    fromCity, toCity, channels,
                    TimeSpan.FromHours(Math.Max(0.01, profile.TripHours)), profile.RiskWeight, taxRate);
                var capital = result.Quantity * (double) Math.Max(0, buy);
                var actual = ActualProfitBasis.Haul(basis, sell, result.Quantity,
                    result.BuyChannel, result.SellChannel, taxRate);
                Add(target, "Transport", "haul", id, toCity, result.NetProfit,
                    capital > 0 ? result.NetProfit / capital * 100 : 0,
                    result.SilverPerHour, result.RiskWeight, 2, now, 0.8,
                    requiredSilver: (long) capital, requiredWeight: result.RequiredWeight,
                    actualProfit: actual?.Profit, profitBasis: actual?.Basis);
            }
            catch (Exception exception)
            {
                CaptureLog.WriteWarn(typeof(OpportunityCollector), $"Transport {id}: {exception.Message}");
            }
        }
    }
}
