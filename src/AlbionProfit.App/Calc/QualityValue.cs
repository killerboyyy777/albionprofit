namespace AlbionProfit.App.Calc;

/// <summary>Quality-aware expected value: distribution 0.689/0.25/0.05/0.01/0.001.</summary>
public static class QualityValue
{
    public static readonly double[] Distribution = [0.689, 0.25, 0.05, 0.01, 0.001];

    public static double Expected(IReadOnlyList<long> prices, int specPoints)
    {
        if (prices.Count == 0) return 0;
        var shift = Math.Clamp(specPoints / 10_000d * 0.25, 0, 0.25);
        var weights = Distribution.ToArray();
        var others = weights.Skip(1).Sum();
        var moved = 0d;
        for (var index = 1; index < weights.Length; index++)
        {
            var add = shift * weights[index] / others;
            weights[index] += add;
            moved += add;
        }
        weights[0] -= moved;

        var expected = 0d;
        for (var index = 0; index < weights.Length; index++)
        {
            var price = PriceAt(prices, index);
            expected += weights[index] * price;
        }
        return expected;
    }

    /// <summary>Missing quality falls back to the nearest lower priced quality.</summary>
    private static long PriceAt(IReadOnlyList<long> prices, int quality)
    {
        for (var index = quality; index >= 0; index--)
            if (index < prices.Count && prices[index] > 0) return prices[index];
        for (var index = quality + 1; index < prices.Count; index++)
            if (prices[index] > 0) return prices[index];
        return 0;
    }
}
