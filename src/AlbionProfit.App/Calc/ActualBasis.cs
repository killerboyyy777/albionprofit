namespace AlbionProfit.App.Calc;

/// <summary>
/// One profit figure together with the basis that produced it. "Actual" means three
/// different things in this app (a real flip, a real sell against an estimated craft,
/// or a haul priced off a real buy), so a number is never shown without stating which
/// basis it uses. Every fee below goes through <see cref="FlipCalculator.Fees"/>:
/// additive on gross, each rounded up once.
/// </summary>
public sealed record ActualProfitLine(double Profit, string Basis);

public static class ActualProfitBasis
{
    public const string TradesLabel = "Actual sell - actual buy";
    public const string CraftLabel = "Actual sell / estimated cost";
    public const string HaulLabel = "Fee-net actual buy / estimated sell";

    /// <summary>Real sell minus real buy, no fees - flips and enchant chains.</summary>
    public static ActualProfitLine? Trades(ActualBasis basis) =>
        basis.HasBuy && basis.HasSell
            ? new(basis.SellPrice!.Value - basis.BuyPrice!.Value, TradesLabel)
            : null;

    /// <summary>Real sell minus the estimated per-unit craft cost.</summary>
    public static ActualProfitLine? Craft(ActualBasis basis, double estimatedCostPerUnit) =>
        basis.HasSell
            ? new(basis.SellPrice!.Value - estimatedCostPerUnit, CraftLabel)
            : null;

    /// <summary>
    /// A haul priced off the real buy leg against an estimated exit. The sell pays tax
    /// and its posted-order fee, the actual buy pays its posted-bid fee. Fees are
    /// charged on the whole order and rounded up once, exactly as TransportCalculator
    /// does, so the figure matches the Transport tab.
    /// </summary>
    public static ActualProfitLine? Haul(ActualBasis basis, long estimatedSell, int quantity,
        MarketChannel buyChannel, MarketChannel sellChannel, double taxRate)
    {
        if (!basis.HasBuy || estimatedSell <= 0 || quantity <= 0) return null;
        var buy = (long)Math.Round(basis.BuyPrice!.Value, MidpointRounding.AwayFromZero);
        if (buy <= 0) return null;
        var sellGross = (long)Math.Round(quantity * (double)estimatedSell, MidpointRounding.AwayFromZero);
        var buyGross = (long)Math.Round(quantity * (double)buy, MidpointRounding.AwayFromZero);
        var (tax, setup) = FlipCalculator.Fees(sellGross, taxRate, ChannelPricing.SetupFeeRate(sellChannel));
        var (_, buySetup) = FlipCalculator.Fees(buyGross, 0d, ChannelPricing.SetupFeeRate(buyChannel));
        return new(sellGross - tax - setup - buyGross - buySetup, HaulLabel);
    }

    /// <summary>
    /// "Max buy" is a per-unit threshold, but RequiredSilver is whole-order capital for
    /// craft, transport and enchanting. Divide by the units actually bought before the
    /// watch rule compares it with a unit price. Flips already carry a unit price, and
    /// an island's seed cost is already per plot, so neither is divided.
    /// </summary>
    public static double PerUnitBuyPrice(Opportunity opportunity)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        var capital = Math.Max(0, opportunity.RequiredSilver);
        long units = 0;
        if (opportunity.RequiredMaterialQuantities is { Count: > 0 })
            units = opportunity.RequiredMaterialQuantities.Values.Sum(quantity => Math.Max(0, quantity));
        if (units == 0 && opportunity.RequiredWeight > 0)
        {
            var kg = ItemWeights.KgPerUnit(opportunity.ItemId);
            if (kg > 0) units = (long)Math.Round(opportunity.RequiredWeight / kg, MidpointRounding.AwayFromZero);
        }
        return units > 1 ? capital / (double)units : capital;
    }
}
