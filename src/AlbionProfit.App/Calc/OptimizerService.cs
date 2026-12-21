namespace AlbionProfit.App.Calc;

/// <summary>
/// Normalizes unlike metrics to [0,1], applies configurable weights (risk and effort
/// are penalties), then ranks. Profile caps are enforced before normalization.
/// </summary>
public sealed class OptimizerService
{
    private readonly Func<string, bool>? _itemAllowed;

    public OptimizerService(Func<string, bool>? itemAllowed = null) => _itemAllowed = itemAllowed;

    public IReadOnlyList<RankedOpportunity> Rank(
        IReadOnlyList<Opportunity> opportunities,
        OptimizerWeights weights,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(opportunities);
        ArgumentNullException.ThrowIfNull(weights);

        // 0 means no rows and negatives normalize to 0 in OptimizerWeights.
        if (weights.TopN <= 0) return [];

        var pool = opportunities.Where(opportunity => _itemAllowed?.Invoke(opportunity.ItemId) ?? true).ToArray();
        if (pool.Length == 0) return [];

        var profitRange = Range(pool.Select(opportunity => opportunity.ExpectedProfit));
        var roiRange = Range(pool.Select(opportunity => opportunity.RoiPercent));
        var silverRange = Range(pool.Select(opportunity => opportunity.SilverPerHour));
        var riskRange = Range(pool.Select(opportunity => opportunity.Risk));
        var effortRange = Range(pool.Select(opportunity => opportunity.Effort));

        var total = weights.SilverPerHour + weights.Roi + weights.AbsoluteProfit + weights.Risk + weights.Effort;
        if (total <= 0)
        {
            weights = new OptimizerWeights
            {
                SilverPerHour = 1, Roi = 1, AbsoluteProfit = 1, Risk = 1, Effort = 1, TopN = weights.TopN
            };
            total = 5;
        }

        var ranked = new List<RankedOpportunity>(pool.Length);
        foreach (var opportunity in pool)
        {
            var silver = Normalize(opportunity.SilverPerHour, silverRange);
            var roi = Normalize(opportunity.RoiPercent, roiRange);
            var profit = Normalize(opportunity.ExpectedProfit, profitRange);
            var riskPenalty = 1 - Normalize(opportunity.Risk, riskRange);
            var effortPenalty = 1 - Normalize(opportunity.Effort, effortRange);

            var contributions = new (string Name, double Value)[]
            {
                ("silver/hour", weights.SilverPerHour * silver),
                ("ROI", weights.Roi * roi),
                ("absolute profit", weights.AbsoluteProfit * profit),
                ("low risk", weights.Risk * riskPenalty),
                ("low effort", weights.Effort * effortPenalty)
            };
            var score = contributions.Sum(contribution => contribution.Value) / total;
            var ageFactor = 1d / (1d + opportunity.AgeHours(now) / 24d);
            score *= Math.Clamp(opportunity.Confidence, 0d, 1d) * ageFactor;

            var best = contributions.OrderByDescending(contribution => contribution.Value).First();
            ranked.Add(new RankedOpportunity(opportunity, score, $"Strongest: {best.Name}"));
        }

        return ranked.OrderByDescending(entry => entry.Score).Take(weights.TopN).ToArray();
    }

    private static (double Min, double Max) Range(IEnumerable<double> values)
    {
        var array = values.ToArray();
        return (array.Min(), array.Max());
    }

    private static double Normalize(double value, (double Min, double Max) range) =>
        range.Max > range.Min ? (value - range.Min) / (range.Max - range.Min) : 0.5d;
}
