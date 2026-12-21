namespace AlbionProfit.App.Calc;

/// <summary>
/// The single sales-tax rule shared by the island, transport and flip calculators.
/// The account rate is authoritative; Premium caps it at the game's 4% rate instead
/// of adding a second, independent "Premium tax" constant in every module.
/// </summary>
public static class TaxResolver
{
    /// <summary>Fixed 8% rate without Premium (the account default).</summary>
    public const double StandardRate = 0.08;

    /// <summary>Premium caps the account rate at 4%, it does not add a discount on top.</summary>
    public const double PremiumCap = 0.04;

    /// <summary>Legal lower bound of the in-game tax band.</summary>
    public const double MinimumRate = 0.04;

    /// <summary>
    /// Resolve the rate for an account. A missing or non-positive rate is discarded in
    /// favour of the standard rate (tax is a game rule, not a free-form user input), a
    /// supplied rate is clamped into the legal band, and Premium takes the cap.
    /// </summary>
    public static double RateFor(bool premium, double? accountRate)
    {
        var rate = accountRate is > 0
            ? Math.Clamp(accountRate.Value, MinimumRate, StandardRate)
            : StandardRate;
        return premium ? Math.Min(rate, PremiumCap) : rate;
    }
}
