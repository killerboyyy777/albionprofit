namespace AlbionProfit.App.Calc;

/// <summary>Per-calculator channels for the enchant chain's buy and sell legs.</summary>
public sealed record EnchantTradeOptions(
    MarketChannel BuyChannel,
    MarketChannel SellChannel)
{
    public static readonly EnchantTradeOptions Default =
        new(MarketChannel.Instant, MarketChannel.Instant);
}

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
        double taxRate = 0.08,
        EnchantTradeOptions? options = null)
    {
        var tax = TaxResolver.RateFor(premium, taxRate);
        var trade = options ?? EnchantTradeOptions.Default;
        var setupRate = ChannelPricing.SetupFeeRate(trade.SellChannel);
        data.EnchantRequirements.TryGetValue(targetKey, out var requirement);
        var baseKnown = prices.TryGetValue(baseKey, out var basePrice) && basePrice > 0;
        var resourceKnown = requirement is null
                            || (prices.TryGetValue(requirement.ResourceId, out var resourcePrice)
                                && resourcePrice > 0);
        var enchantedKnown = prices.TryGetValue(targetKey, out var enchantedPrice) && enchantedPrice > 0;
        var resourceCost = requirement is null || !resourceKnown
            ? 0
            : requirement.Count * prices.GetValueOrDefault(requirement.ResourceId);
        var known = baseKnown && resourceKnown && enchantedKnown;
        // Sourced correction 9: each fee rounds up once on its OWN gross and is ADDITIVE.
        // The sell leg pays tax + setup on the enchanted price; the buy leg pays its own
        // setup on (base + resources) when posted. Nothing is charged on after-tax proceeds.
        var (taxFee, setupFee) = known
            ? FlipCalculator.Fees(enchantedPrice, tax, setupRate)
            : (0d, 0d);
        var buySetupFee = known
            ? Math.Ceiling((basePrice + resourceCost) * ChannelPricing.SetupFeeRate(trade.BuyChannel))
            : 0d;
        var profit = known
            ? enchantedPrice - taxFee - setupFee - basePrice - resourceCost - buySetupFee
            : 0;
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
        double taxRate = 0.08,
        EnchantTradeOptions? options = null)
    {
        // Sourced correction 13: the base item's own price is required, not just the
        // @1..@3 steps and their resources. Without it every step's cost is fabricated.
        var baseKnown = prices.TryGetValue(baseId, out var basePrice) && basePrice > 0;
        var steps = new List<EnchantStepResult>();
        var cost = basePrice;
        var previous = baseId;
        for (var level = 1; level <= 3; level++)
        {
            var target = $"{baseId}@{level}";
            if (!data.EnchantRequirements.ContainsKey(target)) break;
            steps.Add(CalculateStep(previous, target, prices, data, premium, taxRate, options));
            cost += prices.GetValueOrDefault(data.EnchantRequirements[target].ResourceId)
                    * data.EnchantRequirements[target].Count;
            previous = target;
        }

        // A non-enchantable item has no trade to make. Without this, a zero-step
        // chain still charges sell fees on the base item and reports a fabricated
        // loss (e.g. -80 on a 1000 base at 8% tax). No steps means no profit.
        if (steps.Count == 0)
            return new EnchantChainResult(baseId, steps, cost, basePrice, 0, baseKnown);

        var final = prices.GetValueOrDefault(previous);
        var tax = TaxResolver.RateFor(premium, taxRate);
        var trade = options ?? EnchantTradeOptions.Default;
        var (taxFee, setupFee) = FlipCalculator.Fees(final, tax,
            ChannelPricing.SetupFeeRate(trade.SellChannel));
        // The posted buy leg pays its setup fee on the whole input spend (base + all
        // resources), rounded up once, exactly like the per-step buy charge.
        var buySetupFee = Math.Ceiling(cost * ChannelPricing.SetupFeeRate(trade.BuyChannel));
        var allKnown = baseKnown && steps.All(step => step.PricesKnown);
        return new EnchantChainResult(baseId, steps, cost, final,
            allKnown ? final - taxFee - setupFee - cost - buySetupFee : 0, allKnown);
    }

    private static int LevelOf(string key)
    {
        var at = key.IndexOf('@', StringComparison.Ordinal);
        return at >= 0 && at + 1 < key.Length && char.IsDigit(key[at + 1]) ? key[at + 1] - '0' : 0;
    }
}
