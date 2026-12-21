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
            var riskPenalty = Penalty(opportunity.Risk, riskRange);
            var effortPenalty = Penalty(opportunity.Effort, effortRange);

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
        // NaN and infinities poison Min/Max (every comparison against NaN is false),
        // which used to collapse every row to the neutral 0.5 in Normalize. Consider
        // only finite values so one bad metric cannot flatten the whole ranking. With
        // no finite values the degenerate (0,0) range keeps finite rows neutral while
        // the special cases in Normalize still order +inf above -inf/NaN.
        var finite = values.Where(double.IsFinite).ToArray();
        return finite.Length == 0 ? (0d, 0d) : (finite.Min(), finite.Max());
    }

    private static double Normalize(double value, (double Min, double Max) range)
    {
        // Non-finite metrics bypass the arithmetic: (NaN-min)/(max-min) is NaN and
        // (inf-min)/(inf-min) is inf/inf = NaN, so both used to poison the score and
        // sink a genuinely best (+inf) row. Map +inf to the range maximum (best) and
        // NaN/-inf to the worst slot. Finite values keep the original formula, so
        // their ordering and tie stability are unchanged.
        if (double.IsPositiveInfinity(value)) return 1d;
        if (!double.IsFinite(value)) return 0d; // NaN and -infinity are the worst.
        return range.Max > range.Min ? (value - range.Min) / (range.Max - range.Min) : 0.5d;
    }

    private static double Penalty(double value, (double Min, double Max) range)
    {
        // Risk and effort are penalty metrics: the score adds (1 - Normalize), so a
        // larger value earns a smaller "low risk"/"low effort" bonus. A non-finite
        // value must never earn that bonus: -Normalize(NaN/-inf) used to become 1
        // (best) for these terms, so treat every non-finite penalty metric as the
        // worst slot (0 contribution). +inf normalizes to the range maximum, which
        // also yields penalty 0, consistent with Normalize. Finite values keep the
        // original formula, so their ordering and tie stability are unchanged.
        if (!double.IsFinite(value)) return 0d;
        return 1d - Normalize(value, range);
    }
}
