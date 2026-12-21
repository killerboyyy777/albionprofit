namespace AlbionProfit.App.Calc;

/// <summary>Common shape every module emits so the optimizer can compare unlike opportunities.</summary>
public sealed record Opportunity(
    string Module,
    string Kind,
    string ItemId,
    string Target,
    double ExpectedProfit,
    double RoiPercent,
    double SilverPerHour,
    double Risk,
    double Effort,
    DateTimeOffset DataAsOf,
    double Confidence,
    long RequiredSilver = 0,
    IReadOnlyList<string>? RequiredMaterials = null,
    double RequiredWeight = 0,
    int RequiredIslandSize = 0,
    int RequiredLaborerSlots = 0,
    int Quality = 1,
    string Origin = "",
    IReadOnlyDictionary<string, long>? RequiredMaterialQuantities = null,
    double? ActualProfit = null,
    string? ProfitBasis = null,
    /// <summary>
    /// Display label (e.g. a city-to-city route) kept separate from <see cref="Target"/>.
    /// Watch rules match the real sell city in Target; views can show this label instead
    /// of losing the route text when Target stops carrying it.
    /// </summary>
    string? TargetLabel = null)
{
    public double AgeHours(DateTimeOffset now) => Math.Max(0, (now - DataAsOf).TotalHours);

    /// <summary>Route label for display; Target stays the real sell city for watch rules.</summary>
    public string TargetDisplay => string.IsNullOrEmpty(TargetLabel) ? Target : TargetLabel;
}

public sealed record RankedOpportunity(
    Opportunity Opportunity,
    double Score,
    string Reason,
    string DoabilityReason = "");

public sealed class OptimizerWeights
{
    public double SilverPerHour { get; set; } = 0.35;

    public double Roi { get; set; } = 0.25;

    public double AbsoluteProfit { get; set; } = 0.2;

    public double Risk { get; set; } = 0.1;

    public double Effort { get; set; } = 0.1;

    private int _topN = 20;

    /// <summary>Ranked rows to keep. Negatives normalize to 0; 0 means no rows.</summary>
    public int TopN
    {
        get => _topN;
        set => _topN = value < 0 ? 0 : value;
    }

    public OptimizerWeights Clone() => new()
    {
        SilverPerHour = SilverPerHour,
        Roi = Roi,
        AbsoluteProfit = AbsoluteProfit,
        Risk = Risk,
        Effort = Effort,
        TopN = TopN
    };
}

public sealed record OptimizerPreset(string Name, OptimizerWeights Weights);
