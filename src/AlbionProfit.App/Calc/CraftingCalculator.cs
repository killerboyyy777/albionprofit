namespace AlbionProfit.App.Calc;

public sealed record CraftInput
{
    public required string ItemId { get; init; }

    public bool Specialty { get; init; }

    /// <summary>City where the craft happens; specialty applies only when it matches the item's city.</summary>
    public string City { get; init; } = "";

    public bool Focus { get; init; }

    public double DailyBonus { get; init; }

    /// <summary>
    /// General hideout production bonus (PL). When set, the royal-city base 18 and city
    /// specialty are replaced. Kept separate from <see cref="HideoutQualityBonus"/> so the
    /// two hideout sources can be entered and validated independently.
    /// </summary>
    public double? HideoutBonus { get; init; }

    /// <summary>Specialized hideout bonus from quality buildings, added to the general bonus.</summary>
    public double HideoutQualityBonus { get; init; }

    public double FeePer100Nutrition { get; init; } = 8;

    /// <summary>
    /// Effective focus efficiency spec level: either the consolidated spec value shown in
    /// the game, or mastery plus the sibling nodes that feed it. The calculator applies one
    /// multiplier and an efficiency cap; it does not reconstruct the Destiny Board tree.
    /// </summary>
    public int SpecLevel { get; init; }

    public bool Premium { get; init; }

    public double TaxRate { get; init; } = 0.08;

    /// <summary>How each leg trades: an Order on either side pays the 2.5% posting fee.</summary>
    public MarketChannelPair Channels { get; init; } = MarketChannelPair.Default;

    public bool Refining { get; init; }

    public required IReadOnlyDictionary<string, long> MaterialPrices { get; init; }

    public long BmBuyPrice { get; init; }

    public long CitySellPrice { get; init; }

    public string JournalCity { get; init; } = "Bridgewatch";
}

public sealed record CraftResult(
    string ItemId,
    double ProductionBonus,
    double Rrr,
    double MaterialCost,
    double StationFee,
    double FocusCost,
    double JournalProfit,
    double TotalSilverCost,
    double CostPerUnit,
    double MarginBm,
    double MarginCity,
    int Batch,
    bool FeeKnown,
    string? MissingMaterial,
    IReadOnlyList<MaterialLine> Materials,
    /// <summary>ceil(material spend × 2.5%) when materials are bought via a posted bid.</summary>
    double BuySetupFee = 0);

/// <summary>
/// Craft/refining math shared by both calculators. Formulas cross-checked against
/// AlbionSnipe's craft cost code and ao-bin-dumps item values. Silver fees are rounded
/// up once on the whole order, never as exact per-unit doubles.
/// </summary>
public static class CraftingCalculator
{
    /// <summary>Station fee = item value × this rate × nutrition fee / 100 × batch.</summary>
    public const double StationFeeRate = 0.1125;

    public const int GearEfficiencyCap = 40_000;
    public const int ConsumableEfficiencyCap = 55_000;
    public const double CapeFocusMultiplier = 370d;
    public const double BagFocusMultiplier = 340d;
    public const string BlackMarketCity = "Black Market";

    private static readonly Dictionary<string, string> RefinedCities = new(StringComparer.Ordinal)
    {
        ["PLANKS"] = "Fort Sterling",
        ["CLOTH"] = "Lymhurst",
        ["STONEBLOCK"] = "Bridgewatch",
        ["LEATHER"] = "Martlock",
        ["METALBAR"] = "Thetford"
    };

    public static bool IsConsumable(string itemId)
    {
        var upper = itemId.ToUpperInvariant();
        return upper.Contains("POTION", StringComparison.Ordinal)
               || upper.Contains("MEAL", StringComparison.Ordinal)
               || upper.Contains("FOOD", StringComparison.Ordinal);
    }

    /// <summary>Crafting never sources materials from the Black Market destination.</summary>
    public static IReadOnlyList<string> CraftCities(IEnumerable<string> locations) =>
        locations.Where(city => !string.Equals(city, BlackMarketCity, StringComparison.OrdinalIgnoreCase))
            .ToArray();

    public static CraftResult Calculate(CraftInput input, CraftCatalog data)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(data);

        var materials = data.ResolveTree(input.ItemId, input.Refining);
        var batch = BatchOf(data, input.ItemId);
        // A hideout replaces the royal-city base 18 and drops city specialty entirely.
        var inCity = !input.HideoutBonus.HasValue
                     && input.Specialty
                     && ResolveSpecialtyCity(data, input) is { } specialtyCity
                     && string.Equals(specialtyCity, input.City, StringComparison.Ordinal);
        var specialtyBonus = inCity ? (input.Refining ? 40d : 15d) : 0d;
        var productionBonus = (input.HideoutBonus ?? 18d)
                              + input.HideoutQualityBonus
                              + input.DailyBonus
                              + (input.Focus ? 59d : 0d)
                              + specialtyBonus;
        var rrr = productionBonus <= 0 ? 0 : productionBonus / (100d + productionBonus);

        var materialCost = 0d;
        string? missing = null;
        foreach (var material in materials)
        {
            if (!input.MaterialPrices.TryGetValue(material.Id, out var price) || price <= 0)
            {
                missing ??= material.Id;
                continue;
            }
            var quantity = material.Refundable ? material.Count * (1d - rrr) : material.Count;
            materialCost += quantity * price;
        }

        var feeKnown = data.ItemValues.TryGetValue(input.ItemId, out var itemValue);
        // T1/T2 stations are free; every other tier charges the nutrition fee per unit
        // crafted, rounded up once on the order.
        var stationFee = feeKnown && InferTier(input.ItemId) > 2
            ? Math.Ceiling(itemValue * StationFeeRate * input.FeePer100Nutrition / 100d * batch)
            : 0d;
        var focusCost = input.Focus ? FocusCost(data, input) : 0d;
        var journalProfit = JournalProfit(data, input, materials);
        // A posted buy order pays 2.5% on the material spend as well as the sell-side fee.
        var buySetupFee = Math.Ceiling(materialCost * ChannelPricing.SetupFeeRate(input.Channels.Buy));
        // One silver rounding on the final order, not per material or per unit.
        var total = Math.Ceiling(materialCost + stationFee + buySetupFee - journalProfit);
        var perUnit = total / batch;

        var taxRate = EffectiveTaxRate(input);
        var setupRate = ChannelPricing.SetupFeeRate(input.Channels.Sell);
        double NetProceeds(long price)
        {
            if (price <= 0) return 0;
            var (tax, setup) = FlipCalculator.Fees(price, taxRate, setupRate);
            return price - tax - setup;
        }

        // A skipped material price would price that input as free, so no margin is shown.
        var hasMissing = missing is not null;
        var marginBm = !hasMissing && input.BmBuyPrice > 0
            ? NetProceeds(input.BmBuyPrice) - perUnit : 0;
        var marginCity = !hasMissing && input.CitySellPrice > 0
            ? NetProceeds(input.CitySellPrice) - perUnit : 0;

        return new CraftResult(
            input.ItemId, productionBonus, rrr, materialCost, stationFee, focusCost, journalProfit,
            total, perUnit, marginBm, marginCity, batch, feeKnown, missing, materials, buySetupFee);
    }

    private static int BatchOf(CraftCatalog data, string itemId)
    {
        var batch = data.Batches.GetValueOrDefault(itemId, 1);
        return batch < 1 ? 1 : batch;
    }

    private static double EffectiveTaxRate(CraftInput input) =>
        input.Premium ? Math.Min(input.TaxRate, 0.04) : input.TaxRate;

    /// <summary>
    /// Base focus divided by 2^(min(effective spec × multiplier, cap)/10000). The cap is
    /// 40,000 for gear/refining and 55,000 for meals and potions; the latter is charged
    /// per unit, so the order total is the per-unit value × batch, rounded up once.
    /// </summary>
    public static double FocusCost(CraftCatalog data, CraftInput input)
    {
        if (!data.FocusBase.TryGetValue(input.ItemId, out var baseFocus)) return 0;
        var multiplier = FocusMultiplier(input.ItemId);
        var cap = IsConsumable(input.ItemId) ? ConsumableEfficiencyCap : GearEfficiencyCap;
        var efficiency = Math.Min(Math.Max(input.SpecLevel, 0) * multiplier, cap);
        var perUnit = baseFocus / Math.Pow(2d, efficiency / 10_000d);
        var batch = IsConsumable(input.ItemId) ? BatchOf(data, input.ItemId) : 1;
        return Math.Ceiling(perUnit * batch);
    }

    private static double FocusMultiplier(string itemId)
    {
        var baseId = itemId.Split('@')[0];
        if (baseId.Contains("_CAPE", StringComparison.Ordinal)
            || baseId.EndsWith("_CAPE", StringComparison.Ordinal)) return CapeFocusMultiplier;
        if (baseId.Contains("_BAG", StringComparison.Ordinal)
            || baseId.Contains("_SATCHEL", StringComparison.Ordinal)) return BagFocusMultiplier;
        if (baseId.EndsWith("_CRYSTAL", StringComparison.Ordinal)) return 252.15;
        if (baseId.EndsWith("_AVALON", StringComparison.Ordinal)
            || baseId.EndsWith("_HELL", StringComparison.Ordinal)
            || baseId.EndsWith("_KEEPER", StringComparison.Ordinal)
            || baseId.EndsWith("_MORGANA", StringComparison.Ordinal)
            || baseId.EndsWith("_UNDEAD", StringComparison.Ordinal)
            || baseId.EndsWith("_FEY", StringComparison.Ordinal)
            || baseId.EndsWith("_DRAGON", StringComparison.Ordinal)
            || baseId.Contains("_ARTEFACT_", StringComparison.Ordinal)) return 265d;
        return 280d;
    }

    /// <summary>
    /// Metadata has no bc for refined resources. Map the refined family back to the city
    /// that specializes its raw material so the +40 refining bonus can actually apply.
    /// Meals specialize in Caerleon and potions in Brecilien; both grant the normal +15.
    /// </summary>
    private static string? ResolveSpecialtyCity(CraftCatalog data, CraftInput input)
    {
        if (data.SpecialtyCity.TryGetValue(input.ItemId, out var city) && city.Length > 0)
            return city;

        var baseId = input.ItemId.Split('@')[0];
        if (CraftCatalog.IsRefined(input.ItemId))
            foreach (var (family, rawCity) in RefinedCities)
                if (baseId.Contains("_" + family, StringComparison.Ordinal)) return rawCity;

        if (IsConsumable(input.ItemId))
            return input.ItemId.Contains("POTION", StringComparison.OrdinalIgnoreCase)
                ? "Brecilien" : "Caerleon";
        return null;
    }

    /// <summary>
    /// A full journal pays sales tax (4% premium / 8% otherwise) plus the 2.5% posting
    /// fee when sold as an order. Empty journals cost the cheaper of the market ask and
    /// the NPC price; taking the city ask alone overstated fill cost in cheap cities.
    /// </summary>
    private static double JournalProfit(CraftCatalog data, CraftInput input, IReadOnlyList<MaterialLine> materials)
    {
        if (!data.JournalBranch.TryGetValue(input.ItemId, out var code)
            || !data.JournalBranchIds.TryGetValue(code, out var branch))
            return 0;

        var tier = InferTier(input.ItemId);
        if (tier <= 0 || !data.JournalTiers.TryGetValue(tier, out var journalTier)
            || journalTier.Cap <= 0 || journalTier.Npc <= 0)
            return 0;
        data.FamePerResource.TryGetValue(tier, out var famePerResource);
        if (famePerResource <= 0) return 0;

        var enchant = Enchantment(input.ItemId);
        var fame = materials.Where(material => material.Refundable)
            .Sum(material => material.Count * famePerResource * Math.Pow(2, enchant));
        fame *= data.FameFactor.GetValueOrDefault(input.ItemId, 1d);

        var books = (int)Math.Floor(fame / journalTier.Cap);
        if (books <= 0) return 0;

        var emptyId = $"T{tier}_JOURNAL_{branch}_EMPTY";
        var fullId = $"T{tier}_JOURNAL_{branch}_FULL";
        var emptyMarket = CityPrice(data, emptyId, input.JournalCity, journalTier.Npc);
        var empty = Math.Min(emptyMarket, journalTier.Npc);
        var full = CityPrice(data, fullId, input.JournalCity, 0);
        if (full <= 0) return 0;

        var (tax, setup) = FlipCalculator.Fees((long)Math.Ceiling(full),
            EffectiveTaxRate(input), ChannelPricing.SetupFeeRate(input.Channels.Sell));
        return books * (full - tax - setup - empty);
    }

    private static double CityPrice(CraftCatalog data, string id, string city, double fallback)
    {
        if (data.JournalByCity.TryGetValue(id, out var byCity)
            && byCity.TryGetValue(city, out var price)) return price;
        return data.JournalMin.GetValueOrDefault(id, fallback);
    }

    private static int InferTier(string id)
    {
        var index = id.IndexOf('T', StringComparison.Ordinal);
        return index >= 0 && index + 1 < id.Length && char.IsDigit(id[index + 1]) ? id[index + 1] - '0' : 0;
    }

    private static int Enchantment(string id)
    {
        var index = id.IndexOf('@', StringComparison.Ordinal);
        return index >= 0 && index + 1 < id.Length && char.IsDigit(id[index + 1]) ? id[index + 1] - '0' : 0;
    }
}

/// <summary>Refining uses the same engine with the +40 refining specialty.</summary>
public static class RefiningCalculator
{
    public static CraftResult Calculate(CraftInput input, CraftCatalog data) =>
        CraftingCalculator.Calculate(input with { Refining = true }, data);
}
