using AlbionProfit.App.Capture;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.Calc;

/// <summary>Turns each module's results into the common opportunity shape.</summary>
public sealed class OpportunityCollector
{
    public async Task<IReadOnlyList<Opportunity>> CollectAsync(CancellationToken cancellationToken = default)
    {
        var opportunities = new List<Opportunity>();
        var now = DateTimeOffset.UtcNow;
        var ids = AppServices.CurrentHotSet.Take(20).ToArray();
        if (ids.Length == 0) return opportunities;

        var account = AppServices.Account;
        var profile = AppServices.ActiveCharacter ?? new CharacterProfile();
        var server = account.Server;
        var time = AppServices.TimePerFlip;

        await AddFlipsAsync(opportunities, now, ids, account, profile, server, time, cancellationToken).ConfigureAwait(false);
        await AddCraftsAsync(opportunities, now, account, profile.City, server, time, cancellationToken).ConfigureAwait(false);
        await AddEnchantsAsync(opportunities, now, account, profile, server, time, cancellationToken).ConfigureAwait(false);
        await AddLabourersAsync(opportunities, now, account, cancellationToken).ConfigureAwait(false);
        await AddIslandAsync(opportunities, now, account, server, cancellationToken).ConfigureAwait(false);
        await AddTransportAsync(opportunities, now, ids, account, profile, server, cancellationToken).ConfigureAwait(false);
        return opportunities;
    }

    private static void Add(
        List<Opportunity> target, string module, string kind, string item, string destination,
        double profit, double roi, double silverPerHour, double risk, double effort,
        DateTimeOffset now, double confidence,
        long requiredSilver = 0, IReadOnlyList<string>? requiredMaterials = null,
        IReadOnlyDictionary<string, long>? requiredMaterialQuantities = null,
        double requiredWeight = 0, int requiredIslandSize = 0, int requiredLaborerSlots = 0,
        string origin = "", int quality = 1,
        double? actualProfit = null, string? profitBasis = null)
    {
        if (profit <= 0) return;
        target.Add(new Opportunity(module, kind, item, destination, profit, roi, silverPerHour,
            risk, effort, now, confidence, requiredSilver, requiredMaterials, requiredWeight,
            requiredIslandSize, requiredLaborerSlots, quality, origin, requiredMaterialQuantities,
            actualProfit, profitBasis));
    }

    /// <summary>
    /// Real buys and sells give an actual cost basis next to the live estimate. A basis
    /// exists only when the character has both a buy and a sell for that item.
    /// </summary>
    public static async Task<(double? Profit, string? Basis)> LookupActualAsync(
        string character, string itemId, CancellationToken ct = default)
    {
        try
        {
            var store = AppServices.ActualTrades;
            if (store is null || string.IsNullOrWhiteSpace(character) || string.IsNullOrWhiteSpace(itemId))
                return (null, null);
            var trades = await store.ListAsync(character, itemId, ct).ConfigureAwait(false);
            var basis = ActualCostBasis.From(trades);
            return basis.HasBuy && basis.HasSell
                ? ((double?) (basis.SellPrice!.Value - basis.BuyPrice!.Value), "Actual")
                : (null, null);
        }
        catch (Exception exception)
        {
            CaptureLog.WriteWarn(typeof(OpportunityCollector), $"Actual basis {itemId}: {exception.Message}");
            return (null, null);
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

    private static CraftInput CraftInputFor(string id, IReadOnlyDictionary<string, long> prices,
        AccountSettings account, string city) => new()
    {
        ItemId = id, Specialty = true, Focus = false, FeePer100Nutrition = 8,
        Premium = AppServices.Premium, TaxRate = AppServices.Premium ? 0.04 : account.DefaultTaxRate,
        MaterialPrices = prices,
        // The active character's city drives specialty and per-city journal prices.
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
                Add(target, "Flipper", "city-flip", flip.ItemId, flip.Route, flip.NetProfit,
                    flip.RoiPercent, flip.SilverPerHour, 1, 2, now, 0.85,
                    requiredSilver: (long) Math.Max(0, flip.BuyPrice),
                    origin: flip.BuyCity, quality: flip.Quality,
                    actualProfit: actual, profitBasis: basis);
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
        AccountSettings account, string city, string server, TimeSpan time, CancellationToken ct)
    {
        var samples = AppServices.CraftCatalog.Recipes.Keys.Take(5).ToArray();
        var trees = samples.ToDictionary(id => id,
            id => AppServices.CraftCatalog.ResolveTree(id), StringComparer.Ordinal);
        var allIds = trees.Values.SelectMany(lines => lines.Select(line => line.Id))
            .Concat(samples).Distinct(StringComparer.Ordinal).ToArray();
        // One market read per collection pass, sliced per recipe below.
        var pricesByItem = await SnapshotPrices.LoadAsync(AppServices.Market, server, allIds, null, ct)
            .ConfigureAwait(true);
        var bmByItem = await SnapshotPrices.BuyOrdersAsync(
            AppServices.Market, server, samples, "Black Market", ct).ConfigureAwait(true);
        foreach (var id in samples)
        {
            try
            {
                var lines = trees[id];
                var materials = lines.Select(line => line.Id).Distinct().ToArray();
                var quantities = lines.GroupBy(line => line.Id)
                    .ToDictionary(group => group.Key, group => group.Sum(line => line.Count), StringComparer.Ordinal);
                var prices = Slice(pricesByItem, materials);
                var exits = Slice(pricesByItem, [id]);
                var bm = bmByItem.GetValueOrDefault(id);
                var input = CraftInputFor(id, prices, account, city) with { BmBuyPrice = bm, CitySellPrice = exits.GetValueOrDefault(id) };
                var craft = CraftingCalculator.Calculate(input, AppServices.CraftCatalog);
                if (craft.MissingMaterial is not null) continue; // never rank an incomplete cost
                var channel = BestChannel.Pick((long)Math.Max(0, craft.CostPerUnit), bm,
                    exits.GetValueOrDefault(id), AppServices.Premium ? 0.04 : account.DefaultTaxRate);
                Add(target, "Crafting", "craft", id, channel.Name, channel.NetProfit,
                    craft.CostPerUnit > 0 ? channel.NetProfit / craft.CostPerUnit * 100 : 0,
                    channel.NetProfit / Math.Max(time.TotalHours, 0.01), 1, 3, now, craft.FeeKnown ? 0.9 : 0.6,
                    requiredSilver: (long) Math.Max(0, craft.TotalSilverCost), requiredMaterials: materials,
                    requiredMaterialQuantities: quantities);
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
                    AppServices.Premium, account.DefaultTaxRate, options);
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
                    branch, 4, 500, 4, 2, 100, "Bridgewatch"),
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
        AccountSettings account, string server, CancellationToken ct)
    {
        // Eggs/milk and meat are separate sale legs; include their ids or their
        // revenue is always zero in the optimizer's island opportunities.
        var ids = IslandCatalog.Activities
            .SelectMany(activity => new[] { activity.Id, activity.OutputId, activity.ProductItemId, activity.MeatItemId })
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        var prices = await SnapshotPrices.LoadAsync(AppServices.Market, server, ids, "Bridgewatch", ct).ConfigureAwait(true);
        foreach (var activity in IslandCatalog.Activities)
        {
            try
            {
                var result = IslandCalculator.Calculate(new IslandInput(activity.Id, "Bridgewatch",
                    true, 20, 1, 30_000, prices, Premium: AppServices.Premium, SellPrices: prices));
                Add(target, "Island", activity.IsPasture ? "pasture" : "plot", activity.Id, activity.OutputId,
                    result.TotalIslandProfit, result.SeedCost > 0 ? result.ProfitPerDay / result.SeedCost * 100 : 0,
                    result.ProfitPerDay / 24d, 1, activity.IsPasture ? 4 : 2, now,
                    result.PricesKnown ? 0.8 : 0.4,
                    requiredSilver: (long) Math.Max(0, result.SeedCost), requiredIslandSize: 1);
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
        var pricesByItem = await SnapshotPrices.LoadAsync(
            AppServices.Market, server, targets, "Bridgewatch", ct).ConfigureAwait(true);
        var sellByItem = await SnapshotPrices.BuyOrdersAsync(
            AppServices.Market, server, targets, "Black Market", ct).ConfigureAwait(true);
        foreach (var id in targets)
        {
            try
            {
                var prices = pricesByItem;
                var sell = sellByItem.GetValueOrDefault(id);
                var route = new TransportRoute("Bridgewatch", "Black Market", id, prices.GetValueOrDefault(id),
                    sell, 1, profile.CarryWeight, profile.Budget, AppServices.Premium, false,
                    TimeSpan.FromHours(1), 2);
                var result = TransportCalculator.Calculate(route);
                var capital = result.Quantity * (double) Math.Max(0, prices.GetValueOrDefault(id));
                Add(target, "Transport", "haul", id, "Black Market", result.NetProfit,
                    capital > 0 ? result.NetProfit / capital * 100 : 0,
                    result.SilverPerHour, result.RiskWeight, 2, now, 0.8,
                    requiredSilver: (long) capital, requiredWeight: result.Quantity);
            }
            catch (Exception exception)
            {
                CaptureLog.WriteWarn(typeof(OpportunityCollector), $"Transport {id}: {exception.Message}");
            }
        }
    }
}
