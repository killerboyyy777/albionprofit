namespace AlbionProfit.App.Calc;

public sealed record CraftInput
{
    public required string ItemId { get; init; }

    public bool Specialty { get; init; }

    /// <summary>City where the craft happens; specialty applies only when it matches the item's city.</summary>
    public string City { get; init; } = "";

    public bool Focus { get; init; }

    public double DailyBonus { get; init; }

    /// <summary>Hideout production bonus; when set, city specialty and the 18 base are replaced.</summary>
    public double? HideoutBonus { get; init; }

    public double FeePer100Nutrition { get; init; } = 8;

    public int SpecLevel { get; init; }

    public bool Premium { get; init; }

    public double TaxRate { get; init; } = 0.08;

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
    IReadOnlyList<MaterialLine> Materials);

/// <summary>
/// Craft/refining math shared by both calculators. Formulas cross-checked against
/// AlbionSnipe's craft cost code and ao-bin-dumps item values.
/// </summary>
public static class CraftingCalculator
{
    public static CraftResult Calculate(CraftInput input, CraftCatalog data)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(data);

        var materials = data.ResolveTree(input.ItemId, input.Refining);
        // A hideout replaces the royal-city base 18 and drops city specialty entirely.
        var inCity = !input.HideoutBonus.HasValue
                     && input.Specialty
                     && data.SpecialtyCity.TryGetValue(input.ItemId, out var specialtyCity)
                     && string.Equals(specialtyCity, input.City, StringComparison.Ordinal);
        var specialtyBonus = inCity ? (input.Refining ? 40d : 15d) : 0d;
        var productionBonus = (input.HideoutBonus ?? 18d)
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
        var stationFee = feeKnown ? itemValue * 0.1125 * input.FeePer100Nutrition / 100d : 0d;
        var focusCost = input.Focus ? FocusCost(data, input) : 0d;
        var journalProfit = JournalProfit(data, input, materials);
        var total = materialCost + stationFee - journalProfit;
        var batch = data.Batches.GetValueOrDefault(input.ItemId, 1);
        if (batch < 1) batch = 1;
        var perUnit = total / batch;

        var tax = input.Premium ? Math.Min(input.TaxRate, 0.04) : input.TaxRate;
        // A missing material price was skipped above, so every downstream margin would be
        // computed as if that input were free. Suppress the profit figures while keeping
        // MissingMaterial intact for the caller's diagnostic.
        var hasMissing = missing is not null;
        var marginBm = !hasMissing && input.BmBuyPrice > 0
            ? input.BmBuyPrice * (1d - tax) - perUnit : double.NegativeInfinity;
        // A posted city sell pays the 2.5% setup fee; filled buy orders do not.
        var marginCity = !hasMissing && input.CitySellPrice > 0
            ? input.CitySellPrice * (1d - tax - FlipCalculator.SetupFeeRate) - perUnit
            : double.NegativeInfinity;

        return new CraftResult(
            input.ItemId, productionBonus, rrr, materialCost, stationFee, focusCost, journalProfit,
            total, perUnit,
            double.IsNegativeInfinity(marginBm) ? 0 : marginBm,
            double.IsNegativeInfinity(marginCity) ? 0 : marginCity,
            batch, feeKnown, missing, materials);
    }

    /// <summary>Base focus divided by 2^(efficiency/10000); the multiplier is 280 for normal items,
    /// 265 for artefacts and 252.15 for crystal items.</summary>
    public static double FocusCost(CraftCatalog data, CraftInput input)
    {
        if (!data.FocusBase.TryGetValue(input.ItemId, out var baseFocus)) return 0;
        var multiplier = FocusMultiplier(input.ItemId);
        var efficiency = input.SpecLevel * multiplier;
        return baseFocus / Math.Pow(2d, efficiency / 10_000d);
    }

    private static double FocusMultiplier(string itemId)
    {
        var baseId = itemId.Split('@')[0];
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
        var empty = CityPrice(data, emptyId, input.JournalCity, journalTier.Npc);
        var full = CityPrice(data, fullId, input.JournalCity, 0);
        return full > 0 ? books * (full - empty) : 0;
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
