using System.Globalization;
using System.Text.Json;
using AlbionProfit.App.Data;

namespace AlbionProfit.App.Calc;

public sealed record TransportRoute(
    string From,
    string To,
    string ItemId,
    long BuyPrice,
    long SellPrice,
    double WeightPerUnit,
    double CarryWeight,
    double Budget,
    bool Premium,
    bool PostSellOrder,
    TimeSpan TripTime,
    double RiskWeight,
    long TeleportFee = 0,
    MarketChannel BuyChannel = MarketChannel.Instant,
    MarketChannel SellChannel = MarketChannel.Instant,
    double? TaxRate = null);

public sealed record TransportResult(
    string From,
    string To,
    string ItemId,
    int Quantity,
    double GrossProfit,
    double Tax,
    double SetupFee,
    double NetProfit,
    double SilverPerHour,
    double RiskWeight,
    double NetAfterTeleport,
    bool BudgetOk,
    string RejectReason,
    /// <summary>quantity x weightPerUnit (kg) - the weight the haul actually needs.</summary>
    double RequiredWeight = 0,
    /// <summary>Unit weight used for the cap, from the dataset's @weight (kg) where known.</summary>
    double WeightPerUnit = 0,
    long BuyPrice = 0,
    long SellPrice = 0,
    MarketChannel BuyChannel = MarketChannel.Instant,
    MarketChannel SellChannel = MarketChannel.Instant,
    /// <summary>Profit before rounding the fees up - the estimate the snapshot basis gives.</summary>
    double EstimatedNetProfit = 0,
    /// <summary>"snapshot estimate" or "actual cost basis" when captured trades were used.</summary>
    string Basis = "snapshot estimate",
    /// <summary>ceil(quantity × buy price × 2.5%) when the buy leg is a posted bid.</summary>
    double BuySetupFee = 0,
    /// <summary>ceil(quantity × sell price × (tax + sell setup rate)) - the single sell-side ceiling Net deducts.</summary>
    double SellFee = 0);

/// <summary>
/// Compatibility shim for callers that still ask TransportTax directly. The rule
/// itself lives in <see cref="TaxResolver"/> so every calculator taxes identically.
/// </summary>
public static class TransportTax
{
    public const double StandardRate = TaxResolver.StandardRate;
    public const double PremiumRate = TaxResolver.PremiumCap;
    public const double MinimumRate = TaxResolver.MinimumRate;

    public static double Clamp(bool premium, double? requested) =>
        TaxResolver.RateFor(premium, requested);
}

/// <summary>
/// Carry capacity model: base character weight + bag + mount. The mount presets
/// are documented constants - the Ox T3..T8 and Mammoth end points come from the
/// game, the intermediate Ox values are configurable assumptions inside that range.
/// </summary>
public static class CarryCapacity
{
    /// <summary>Naked character capacity (kg).</summary>
    public const double BaseKg = 50d;

    public static readonly IReadOnlyDictionary<string, double> Mounts =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["None"] = 0d,
            ["T3 Ox"] = 1503d,
            ["T4 Ox"] = 1800d,
            ["T5 Ox"] = 2100d,
            ["T6 Ox"] = 2400d,
            ["T7 Ox"] = 2800d,
            ["T8 Ox"] = 3200d,
            ["T8 Mammoth"] = 22521d
        };

    public static double For(string? preset) =>
        preset is not null && Mounts.TryGetValue(preset, out var kg) ? kg : 0d;
}

/// <summary>
/// Reads the per-item @weight (kg) values shipped in journal-items.json. The
/// dataset is the same MIT source ItemCatalog uses; it is read once and can be
/// replaced in tests with <see cref="Configure"/>. Tier fallbacks are documented
/// assumptions for ids the dump does not list.
/// </summary>
public static class ItemWeights
{
    public static readonly IReadOnlyDictionary<string, double> Empty =
        new Dictionary<string, double>(StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, double>? _weights;
    private static readonly object Gate = new();

    public static void Configure(IReadOnlyDictionary<string, double>? weights)
    {
        lock (Gate) _weights = weights ?? Empty;
    }

    public static double KgPerUnit(string itemId)
    {
        var weights = Current();
        if (!string.IsNullOrEmpty(itemId) && weights.TryGetValue(itemId, out var kg) && kg > 0) return kg;
        return FallbackKg(itemId);
    }

    private static IReadOnlyDictionary<string, double> Current()
    {
        if (_weights is not null) return _weights;
        lock (Gate)
        {
            if (_weights is not null) return _weights;
            _weights = Load();
            return _weights;
        }
    }

    private static IReadOnlyDictionary<string, double> Load()
    {
        try
        {
            var path = Path.Combine(new DatasetOptions().DataDirectory, DatasetNames.JournalItems);
            if (!File.Exists(path)) return Empty;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("weights", out var node)
                || node.ValueKind != JsonValueKind.Object) return Empty;
            var weights = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var entry in node.EnumerateObject())
                if (entry.Value.ValueKind == JsonValueKind.Number
                    && entry.Value.TryGetDouble(out var kg) && kg > 0)
                    weights[entry.Name] = kg;
            return weights.Count > 0 ? weights : Empty;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable dataset is a missing-price style state: fall back to the
            // documented tier weights rather than guessing a weight of one.
            return Empty;
        }
    }

    // Assumed kg for refined resources by tier, matching the shipped @weight values
    // (T4 0.51, T5 0.76, T6 1.14 and so on). Only used when the dump has no entry.
    private static double FallbackKg(string id)
    {
        var tier = 0;
        for (var i = 0; i + 1 < id.Length; i++)
            if (id[i] == 'T' && char.IsDigit(id[i + 1])) { tier = id[i + 1] - '0'; break; }
        return tier switch
        {
            <= 2 => 0.34,
            3 => 0.34,
            4 => 0.51,
            5 => 0.76,
            6 => 1.14,
            7 => 1.71,
            _ => 2.56
        };
    }
}

/// <summary>One haul: weight and budget cap the quantity, tax and setup fee net the profit.</summary>
public static class TransportCalculator
{
    public static TransportResult Calculate(TransportRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        var taxRate = TaxResolver.RateFor(route.Premium, route.TaxRate);
        var sellChannel = route.SellChannel == MarketChannel.Order || route.PostSellOrder
            ? MarketChannel.Order
            : MarketChannel.Instant;
        var feeRate = ChannelPricing.SetupFeeRate(sellChannel);
        // A posted buy order pays the same 2.5% on the purchase, so it widens the
        // break-even price just like the posted sell side does.
        var buyFeeRate = ChannelPricing.SetupFeeRate(route.BuyChannel);
        var reason = "";
        var quantity = 0;

        if (route.BuyPrice <= 0 || route.SellPrice <= 0)
            reason = "Missing price";
        else if (route.WeightPerUnit <= 0)
            reason = "Unknown weight";
        else if (route.BuyPrice * (1d + buyFeeRate) >= route.SellPrice * (1d - taxRate - feeRate))
            reason = "No net margin";
        else
        {
            // Clamp in double before casting: a huge carry weight casts straight to int
            // as int.MinValue, turning the haul negative. Cap it at int.MaxValue first.
            quantity = (int)Math.Min(int.MaxValue, Math.Floor(Math.Max(0, route.CarryWeight) / route.WeightPerUnit));
            if (route.Budget > 0)
                // Clamp in double before casting: casting the budget cap straight to int
                // overflows to int.MinValue for large budgets, turning the haul negative.
                quantity = Math.Min(quantity, (int)Math.Min(int.MaxValue, Math.Floor(route.Budget / route.BuyPrice)));
            // The floor/cast can land one ulp over the cap: 17 x 0.1 = 1.7000000000000002
            // with a 1.7 kg carry, and the budget quotient can round up past the budget.
            // Clamp the integer quantity against the real caps so the haul never exceeds
            // what the wallet or the mount can actually carry.
            while (quantity > 0 && quantity * route.WeightPerUnit > route.CarryWeight) quantity--;
            if (route.Budget > 0)
            {
                // The product is a long; promoting it to double loses silver above 2^53.
                // A direct Decimal(double) keeps only 15 significant digits, so above ~1e15
                // it can still shrink the budget by tens of silver and empty the haul. Parse
                // the round-trippable "R" representation to preserve the exact value.
                var budget = decimal.Parse(route.Budget.ToString("R", CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture);
                var unitCost = decimal.Parse(route.BuyPrice.ToString("R", CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture);
                while (quantity > 0 && quantity * unitCost > budget) quantity--;
            }
        }

        var gross = quantity * (route.SellPrice - (double)route.BuyPrice);
        // Each fee is rounded UP once for the whole order, not once per unit. The
        // sell-side charges net as ONE ceiling on their combined rate: two ceilings
        // can jump by two silver when the price rises by one (ceil(1,000,001 x 4%)
        // + ceil(1,000,001 x 2.5%) = 50,002), making a higher sell price pay a worse
        // net. The buy leg rounds on its own.
        var sellFee = Math.Ceiling(quantity * route.SellPrice * (taxRate + feeRate));
        var buyFee = Math.Ceiling(quantity * route.BuyPrice * buyFeeRate);
        // The displayed Tax and Fee columns must add up to exactly what Net deducts.
        // The tax keeps its own ceiling, capped at the combined one; the fee takes the
        // remainder, so two separate ceilings can never show more than the real charge.
        var tax = Math.Min(Math.Ceiling(quantity * route.SellPrice * taxRate), sellFee);
        var fee = sellFee - tax;
        var net = gross - sellFee - buyFee;
        // The estimate is the same trade on unrounded fees: it is the snapshot
        // basis quoted before the once-per-order ceilings distort the margin.
        var estimatedNet = gross
                           - quantity * route.SellPrice * taxRate
                           - quantity * route.SellPrice * feeRate
                           - quantity * route.BuyPrice * buyFeeRate;
        // The per-unit test above uses unrounded margins; whole-order rounding can still
        // turn a positive-looking margin into a loss (2 - 1 - 1 - 1 = -1). Reject that
        // instead of accepting a route that actually loses silver.
        if (reason.Length == 0 && quantity > 0 && net <= 0) reason = "No net margin";
        var hours = Math.Max(route.TripTime.TotalHours, 1d / 3600d);
        var budgetOk = quantity > 0 && (route.Budget <= 0 || quantity * route.BuyPrice <= route.Budget);
        var requiredWeight = quantity * route.WeightPerUnit;

        return new TransportResult(route.From, route.To, route.ItemId, quantity, gross, tax, fee, net,
            net / hours, Math.Max(0, route.RiskWeight), net - route.TeleportFee, budgetOk, reason,
            requiredWeight, route.WeightPerUnit, route.BuyPrice, route.SellPrice,
            route.BuyChannel, sellChannel, estimatedNet, "snapshot estimate", buyFee, sellFee);
    }
}
