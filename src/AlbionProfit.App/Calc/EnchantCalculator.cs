namespace AlbionProfit.App.Calc;

public sealed record EnchantStepResult(
    string TargetKey,
    int Level,
    string ResourceId,
    long ResourceCount,
    double BasePrice,
    double ResourceCost,
    double EnchantedPrice,
    double Profit,
    bool PricesKnown);

public sealed record EnchantChainResult(
    string BaseId,
    IReadOnlyList<EnchantStepResult> Steps,
    double TotalCost,
    double FinalPrice,
    double TotalProfit,
    bool AllPricesKnown);

/// <summary>Enchant-step profit: base item + runes/souls/relics versus the enchanted item's price.</summary>
public static class EnchantCalculator
{
    public static EnchantStepResult CalculateStep(
        string baseKey,
        string targetKey,
        IReadOnlyDictionary<string, long> prices,
        CraftCatalog data,
        bool premium,
        double taxRate = 0.08)
    {
        var tax = premium ? Math.Min(taxRate, 0.04) : taxRate;
        data.EnchantRequirements.TryGetValue(targetKey, out var requirement);
        var baseKnown = prices.TryGetValue(baseKey, out var basePrice);
        var resourceKnown = requirement is null || prices.TryGetValue(requirement.ResourceId, out var resourcePrice);
        var enchantedKnown = prices.TryGetValue(targetKey, out var enchantedPrice);
        var resourceCost = requirement is null || !resourceKnown
            ? 0
            : requirement.Count * prices.GetValueOrDefault(requirement.ResourceId);
        var known = baseKnown && resourceKnown && enchantedKnown;
        var profit = known ? enchantedPrice * (1d - tax) - basePrice - resourceCost : 0;
        var level = LevelOf(targetKey);

        return new EnchantStepResult(targetKey, level, requirement?.ResourceId ?? "", requirement?.Count ?? 0,
            baseKnown ? basePrice : 0, resourceCost, enchantedKnown ? enchantedPrice : 0, profit, known);
    }

    /// <summary>@0 → @3 using the enchanted item's market price as the base for the next step.</summary>
    public static EnchantChainResult CalculateChain(
        string baseId,
        IReadOnlyDictionary<string, long> prices,
        CraftCatalog data,
        bool premium,
        double taxRate = 0.08)
    {
        var steps = new List<EnchantStepResult>();
        var cost = prices.GetValueOrDefault(baseId);
        var previous = baseId;
        for (var level = 1; level <= 3; level++)
        {
            var target = $"{baseId}@{level}";
            if (!data.EnchantRequirements.ContainsKey(target)) break;
            steps.Add(CalculateStep(previous, target, prices, data, premium, taxRate));
            cost += prices.GetValueOrDefault(data.EnchantRequirements[target].ResourceId)
                    * data.EnchantRequirements[target].Count;
            previous = target;
        }

        var final = prices.GetValueOrDefault(previous);
        var tax = premium ? Math.Min(taxRate, 0.04) : taxRate;
        return new EnchantChainResult(baseId, steps, cost, final,
            final * (1d - tax) - cost, steps.All(step => step.PricesKnown));
    }

    private static int LevelOf(string key)
    {
        var at = key.IndexOf('@', StringComparison.Ordinal);
        return at >= 0 && at + 1 < key.Length && char.IsDigit(key[at + 1]) ? key[at + 1] - '0' : 0;
    }
}
