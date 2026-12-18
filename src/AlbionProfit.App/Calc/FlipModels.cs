namespace AlbionProfit.App.Calc;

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
    string RejectReason)
{
    public double NetRevenue => SellPrice - Tax - SetupFee;

    public string Route => SellCity == "Black Market" ? $"{BuyCity} → Black Market" : $"{BuyCity} → {SellCity}";
}
