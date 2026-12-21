using AlbionProfit.App.Calc;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 7: OptimizerService used Take(Math.Max(1, weights.TopN)), which turned a
/// TopN of 0 into one row. TopN now flows through a clamping property (negatives
/// normalize to 0, 0 stays meaningful) and the service guards explicitly: 0 or less
/// returns no rows, positive values return exactly that many rows.
/// </summary>
public sealed class NumericsOptimizerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static Opportunity Opp(string item, double profit, double roi, double silver) =>
        new("Flipper", "flip", item, "Black Market", profit, roi, silver, 1, 1, Now, 1);

    // Three distinct opportunities, so every one produces a distinct scored row.
    private static readonly Opportunity[] Three =
    [
        Opp("T4_CLOTH", 100, 5, 1000),
        Opp("T5_BOW", 1000, 10, 100),
        Opp("T6_SWORD", 5000, 20, 10)
    ];

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("Repo root not found.");
        }
    }

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    [Fact]
    public void TopNControlsRowCount()
    {
        var service = new OptimizerService();

        Assert.Empty(service.Rank(Three, new OptimizerWeights { TopN = 0 }, Now));
        Assert.Single(service.Rank(Three, new OptimizerWeights { TopN = 1 }, Now));
        Assert.Equal(3, service.Rank(Three, new OptimizerWeights { TopN = 3 }, Now).Count);
    }

    [Fact]
    public void NegativeTopNNormalizesToZeroAndReturnsNoRows()
    {
        var weights = new OptimizerWeights { TopN = -5 };
        Assert.Equal(0, weights.TopN);
        Assert.Empty(new OptimizerService().Rank(Three, weights, Now));

        var extreme = new OptimizerWeights { TopN = int.MinValue };
        Assert.Equal(0, extreme.TopN);
        Assert.Empty(new OptimizerService().Rank(Three, extreme, Now));
    }

    [Fact]
    public void OptimizerServiceNoLongerForcesOneRow()
    {
        var source = Source("Calc", "OptimizerService.cs");

        Assert.DoesNotContain("Math.Max(1", source);
        Assert.Contains("if (weights.TopN <= 0) return [];", source);
        Assert.Contains("Take(weights.TopN)", source);
    }
}
