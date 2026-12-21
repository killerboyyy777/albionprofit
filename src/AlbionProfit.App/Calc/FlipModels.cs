namespace AlbionProfit.App.Calc;

/// <summary>
/// Documented, configurable assumptions for values that still need in-game verification.
/// The calculators in this wave read these rather than hard-coding folklore.
/// </summary>
public static class SourcedAssumptions
{
    /// <summary>No daily bonus unless the user explicitly opts in (sourced correction 12).</summary>
    public const double DailyBonusDefaultPercent = 0;

    /// <summary>Explicit 10% and 20% overrides.</summary>
    public const double DailyBonusLowPercent = 10;
    public const double DailyBonusHighPercent = 20;

    /// <summary>The 10% bonus applies on nine days in ten; the 20% day is the tenth.</summary>
    public const int DailyBonusCommonDaysInTen = 9;

    /// <summary>BM bids are capped wider than the global 1.4× normal (correction 11).</summary>
    public const double BlackMarketCapMultiple = 2.0;

    /// <summary>
    /// The "Black Market pays 0% tax" claim is unverified; the configured 4% (premium)
    /// / 8% sales tax is used unless an explicit override is supplied.
    /// </summary>
    public const string BlackMarketTaxNote =
        "BM tax assumed 4% with premium / 8% without (0% claim unverified).";
}

/// <summary>How the exit leg is executed: fill a standing buy order or post a sell order.</summary>
public enum ExitGesture
{
    FillBuyOrder,
    PostSellOrder
}

public sealed class FlipFilterOptions
{
    public TimeSpan MaxPriceAge { get; set; } = TimeSpan.FromHours(2);

    public double MinVolume7d { get; set; } = 10;

    /// <summary>Reject a price above this multiple of the 7-day median.</summary>
    public double TrollMultiple { get; set; } = 3.0;

    public int DefaultTierCap { get; set; } = 8;

    public int DefaultEnchantCap { get; set; } = 3;
}

public sealed record FlipInput
{
    public required string ItemId { get; init; }

    public required string BuyCity { get; init; }

    public required string SellCity { get; init; }

    public int Quality { get; init; } = 1;

    public long BuyPrice { get; init; }

    public long SellPrice { get; init; }

    public DateTimeOffset? BuyPriceAt { get; init; }

    public DateTimeOffset? SellPriceAt { get; init; }

    public double Volume7d { get; init; }

    public double Median7d { get; init; }

    /// <summary>Median at the exit city; falls back to the buy-city median when absent.</summary>
    public double? SellMedian7d { get; init; }

    public int Tier { get; init; }

    public int Enchantment { get; init; }

    public string Category { get; init; } = "";

    public bool Premium { get; init; }

    /// <summary>Base sales tax (0.08); premium caps it at 0.04.</summary>
    public double TaxRate { get; init; } = 0.08;

    public ExitGesture Gesture { get; init; } = ExitGesture.FillBuyOrder;

    /// <summary>How the buy leg is executed: a posted buy order pays the 2.5% setup fee.</summary>
    public MarketChannel BuyChannel { get; init; } = MarketChannel.Instant;

    /// <summary>"live" when a captured order supplied either leg, otherwise "snapshot".</summary>
    public string PriceSource { get; init; } = "";

    /// <summary>Time for the whole buy-and-sell round trip, used for silver/hour.</summary>
    public TimeSpan TimePerAction { get; init; } = TimeSpan.FromSeconds(90);

    public int TierCap { get; init; } = 8;

    public int EnchantCap { get; init; } = 3;

    public FlipFilterOptions Filters { get; init; } = new();
}

public sealed record FlipResult(
    string ItemId,
    string BuyCity,
    string SellCity,
    int Quality,
    ExitGesture Gesture,
    long BuyPrice,
    long SellPrice,
    double GrossProfit,
    double Tax,
    double SetupFee,
    double NetProfit,
    double RoiPercent,
    double SilverPerHour,
    double Volume7d,
    double Median7d,
    bool IsAllowed,
    string RejectReason,
    string PriceSource = "snapshot",
    TimeSpan? PriceAge = null,
    /// <summary>ceil(buy price × setup rate) for a posted buy leg; 0 for an instant fill.</summary>
    double BuySetupFee = 0)
{
    public double NetRevenue => SellPrice - Tax - SetupFee - BuySetupFee;

    public string Route => SellCity == "Black Market" ? $"{BuyCity} → Black Market" : $"{BuyCity} → {SellCity}";
}
