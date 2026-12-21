namespace AlbionProfit.App.Calc;

/// <summary>
/// Inputs for one laborer branch. The first seven parameters are the original
/// signature and remain for callers that still want the legacy estimate; the
/// trailing values carry the sourced happiness/housing/gesture model.
/// </summary>
public sealed record LaborerInput(
    string BranchId,
    int Tier,
    double ResourcesPerDay,
    int LaborersPerHouse,
    int Houses,
    /// <summary>Legacy invented upkeep; the sourced model ignores it (0 by default).</summary>
    double DailyUpkeepPerLaborer,
    string City,
    double BedHappiness = 0,
    double TableHappiness = 0,
    double TrophyHappiness = 0,
    int HouseTier = 0,
    bool GuildHall = false,
    bool PostJournal = false,
    bool Premium = false,
    /// <summary>Account-level sales tax rate; resolved through <see cref="TaxResolver"/>.</summary>
    double? AccountTaxRate = null);

public sealed record LaborerResult(
    string BranchId,
    int Tier,
    double FamePerResource,
    double DailyFame,
    /// <summary>Legacy whole books per day (kept so older callers keep their rounding).</summary>
    int BooksPerDay,
    double EmptyPrice,
    double FullPrice,
    double ProfitPerLaborer,
    double ProfitPerHouse,
    double TotalProfit,
    bool PricesKnown,
    // --- sourced model fields ---
    /// <summary>min(150%, 100% + 0.5% x (happiness - 100 x journalTier)).</summary>
    double SourcedFamePerResource = 0d,
    double SourcedDailyFame = 0d,
    double Yield = 1d,
    double Happiness = 0d,
    double BaseReturnPerJournal = 0d,
    double ResourcesPerJournal = 0d,
    double JobsPerDay = 24d / 22d,
    /// <summary>Fractional journals per day, capped by one 22h job per laborer.</summary>
    double FractionalBooksPerDay = 0d,
    double FullPriceNet = 0d,
    double EmptyPriceNpc = 0d,
    double SourcedTax = 0d,
    double SourcedSetupFee = 0d,
    int HouseCapacity = 0,
    double SourcedProfitPerLaborer = 0d,
    double SourcedProfitPerHouse = 0d,
    double SourcedTotalProfit = 0d,
    string Basis = "journal market estimate");

/// <summary>
/// Documented, configurable constants for the wiki laborer model. Values that
/// could not be read from a dataset live here rather than being hard-coded in a
/// calculation, so they can be corrected without touching the math.
/// </summary>
public static class LaborerModel
{
    /// <summary>One job takes 22h, so a laborer yields at most 24/22 journals per day.</summary>
    public const double JobsPerDay = 24d / 22d;
    public const double MaxYield = 1.5d;
    public const double HappinessPerTier = 100d;
    public const double YieldPerHappinessPoint = 0.005d;

    /// <summary>
    /// The 100 x laborerTier baseline already represents a laborer with a
    /// tier-appropriate bed and table, so the bed/table/trophy values supplied to
    /// <see cref="YieldFor"/> are ADDITIONAL happiness points (0 for the common
    /// case). Trophies contribute 5 (general) or 10 (specialized) each.
    /// </summary>
    public const double GeneralTrophyHappiness = 5d;
    public const double SpecializedTrophyHappiness = 10d;

    /// <summary>Shims for older callers; the live path resolves through <see cref="TaxResolver"/>.</summary>
    public const double StandardTaxRate = TaxResolver.StandardRate;
    public const double PremiumTaxRate = TaxResolver.PremiumCap;
    public const double SetupFeeRate = FlipCalculator.SetupFeeRate;

    /// <summary>
    /// Wiki fame-per-resource for crafting journals. T4..T8 match the shipped
    /// journal dataset; T2/T3 are the documented 1.5 / 7.5 values the dataset omits.
    /// </summary>
    public static readonly IReadOnlyDictionary<int, double> FamePerResource =
        new Dictionary<int, double>
        {
            [2] = 1.5, [3] = 7.5, [4] = 22.5, [5] = 90, [6] = 270, [7] = 645, [8] = 1395
        };

    /// <summary>Base crafting-journal returns at 100% yield (wiki, per tier).</summary>
    public static readonly IReadOnlyDictionary<int, double> CraftReturns =
        new Dictionary<int, double>
        {
            [2] = 38d, [3] = 24d, [4] = 16d, [5] = 8d,
            [6] = 5.3333d, [7] = 4.4d, [8] = 4.2d
        };

    /// <summary>Normal house laborer slots by house tier (T3-T4 two, T5-T8 three).</summary>
    public static readonly IReadOnlyDictionary<int, int> HouseCapacities =
        new Dictionary<int, int>
        {
            [2] = 1, [3] = 2, [4] = 2, [5] = 3, [6] = 3, [7] = 3, [8] = 3
        };

    /// <summary>Guild hall slots (7 / 10 / 15 across the low, mid and high tiers).</summary>
    public static readonly IReadOnlyDictionary<int, int> GuildHallCapacities =
        new Dictionary<int, int>
        {
            [2] = 7, [3] = 7, [4] = 7, [5] = 10, [6] = 10, [7] = 15, [8] = 15
        };

    public static double FameFor(CraftCatalog data, int tier) =>
        data.FamePerResource.TryGetValue(tier, out var sourced) && sourced > 0
            ? sourced
            : FamePerResource.GetValueOrDefault(tier);

    public static int CapacityFor(int tier, bool guildHall) =>
        (guildHall ? GuildHallCapacities : HouseCapacities).GetValueOrDefault(tier, 1);

    public static double YieldFor(int laborerTier, int journalTier,
        double bed, double table, double trophies)
    {
        var happiness = HappinessPerTier * laborerTier + bed + table + trophies;
        var yield = 1d + YieldPerHappinessPoint * (happiness - HappinessPerTier * journalTier);
        return Math.Clamp(yield, 0d, MaxYield);
    }
}

/// <summary>Expected filled journals and the empty/full spread, per laborer and per house.</summary>
public static class LaborerCalculator
{
    public static LaborerResult Calculate(LaborerInput input, CraftCatalog data)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(data);

        data.JournalTiers.TryGetValue(input.Tier, out var journalTier);
        var cap = journalTier?.Cap ?? 0;
        var npc = journalTier?.Npc ?? 0;

        var emptyId = $"T{input.Tier}_JOURNAL_{input.BranchId}_EMPTY";
        var fullId = $"T{input.Tier}_JOURNAL_{input.BranchId}_FULL";
        var emptyMarket = Price(data, emptyId, input.City, 0);
        var full = Price(data, fullId, input.City, 0);
        // An empty journal never costs more than the guaranteed NPC price.
        var empty = npc > 0 && emptyMarket > 0 ? Math.Min(emptyMarket, npc)
            : npc > 0 ? npc : emptyMarket;
        var known = full > 0;

        // --- legacy figures, preserved for the original 7-argument callers ---
        data.FamePerResource.TryGetValue(input.Tier, out var legacyFame);
        var legacyDailyFame = Math.Max(0, input.ResourcesPerDay) * legacyFame;
        var books = cap > 0 ? (int)Math.Floor(legacyDailyFame / cap) : 0;
        var legacyJournalProfit = known ? books * (full - empty) : 0;
        var legacyPerLaborer = legacyJournalProfit - Math.Max(0, input.DailyUpkeepPerLaborer);
        var legacyPerHouse = legacyPerLaborer * Math.Max(0, input.LaborersPerHouse);
        var houses = Math.Max(0, input.Houses);

        // --- sourced wiki model ---
        var fame = LaborerModel.FameFor(data, input.Tier);
        var dailyFame = Math.Max(0, input.ResourcesPerDay) * fame;
        var capacity = LaborerModel.CapacityFor(
            input.HouseTier > 0 ? input.HouseTier : input.Tier, input.GuildHall);
        var laborers = Math.Clamp(input.LaborersPerHouse, 0, capacity);
        var yield = LaborerModel.YieldFor(input.Tier, input.Tier,
            input.BedHappiness, input.TableHappiness, input.TrophyHappiness);
        var happiness = LaborerModel.HappinessPerTier * input.Tier
            + input.BedHappiness + input.TableHappiness + input.TrophyHappiness;
        var baseReturn = LaborerModel.CraftReturns.GetValueOrDefault(input.Tier);
        var resourcesPerJournal = baseReturn * yield;

        var fractionalBooks = cap > 0 ? dailyFame / cap : 0d;
        var maxBooks = LaborerModel.JobsPerDay * laborers * houses;
        fractionalBooks = Math.Min(fractionalBooks, maxBooks);

        var taxRate = TaxResolver.RateFor(input.Premium, input.AccountTaxRate);
        var feeRate = input.PostJournal ? LaborerModel.SetupFeeRate : 0d;
        // Fees are rounded UP once per order (the whole batch), never per unit.
        var sourcedTax = Math.Ceiling(fractionalBooks * full * taxRate);
        var sourcedFee = Math.Ceiling(fractionalBooks * full * feeRate);
        // Fee model is additive on gross: each leg is rounded up on its own before
        // being subtracted (wiki example 100,000 - 4,000 - 2,500 = 93,500). The old
        // full * (1 - tax - fee) multiplied the rates together and lost that rounding.
        var fullNet = known
            ? full - Math.Ceiling(full * taxRate) - Math.Ceiling(full * feeRate)
            : 0d;
        var perBook = known ? Math.Max(0, fullNet - empty) : 0d;
        var sourcedTotal = known
            ? Math.Max(0, fractionalBooks * full - sourcedTax - sourcedFee - fractionalBooks * empty)
            : 0d;
        // laborers and houses are both int; 3 x int.MaxValue overflows to 2147483645
        // and understates the divisor. Widen before multiplying so a huge house count
        // divides by the true worker count instead of a wrapped-around one.
        long workerCount = Math.Max(1L, (long)laborers * houses);
        var sourcedPerLaborer = sourcedTotal / workerCount;
        // No houses means no house-level figure. Dividing by zero here produced NaN
        // (0/0) or Infinity whenever a caller cleared the house count, which then
        // poisoned any view that formatted or compared the result.
        var sourcedPerHouse = houses > 0 && laborers > 0 ? sourcedTotal / houses : 0d;

        return new LaborerResult(
            input.BranchId, input.Tier, legacyFame, legacyDailyFame, books,
            empty, full, legacyPerLaborer, legacyPerHouse, legacyPerHouse * houses, known,
            fame, dailyFame, yield, happiness, baseReturn, resourcesPerJournal, LaborerModel.JobsPerDay,
            fractionalBooks, fullNet, npc, sourcedTax, sourcedFee, capacity,
            sourcedPerLaborer, sourcedPerHouse, sourcedTotal, "journal market estimate");
    }

    private static double Price(CraftCatalog data, string id, string city, double fallback)
    {
        if (data.JournalByCity.TryGetValue(id, out var byCity)
            && byCity.TryGetValue(city, out var price)) return price;
        return data.JournalMin.GetValueOrDefault(id, fallback);
    }
}
