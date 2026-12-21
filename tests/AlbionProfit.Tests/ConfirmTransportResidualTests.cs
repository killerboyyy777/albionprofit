using System.Text.RegularExpressions;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Confirms the three residual transport findings: the Tax/Fee columns must add up to
/// the single sell-side ceiling Net deducts, a round-net reject must never reach the
/// grid, and the budget clamp must compare in decimal above double precision.
/// All routes are literals; no dataset or network is needed.
/// </summary>
public sealed class ConfirmTransportResidualTests
{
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

    private static string Compact(string source) => Regex.Replace(source, @"\s+", " ");

    // ---- Finding 2: displayed Tax + Fee is exactly the deduction in Net ------------------

    [Fact]
    public void Finding2_TaxAndFeeColumnsAddUpToTheCombinedSellFee()
    {
        // qty 3, sell 10, Premium 4%, posted sell 2.5%: separate ceilings give
        // ceil(1.2)=2 + ceil(0.75)=1 = 3, but Net deducts only ceil(1.95)=2.
        var route = new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            true, true, TimeSpan.FromHours(1), 1, TaxRate: 0.04,
            SellChannel: MarketChannel.Order);
        var result = TransportCalculator.Calculate(route);

        Assert.Equal(3, result.Quantity);
        Assert.Equal(2d, result.SellFee);
        Assert.Equal(2d, result.Tax);       // min(own ceiling 2, combined 2)
        Assert.Equal(0d, result.SetupFee);  // the remainder of the combined ceiling
        Assert.Equal(result.SellFee, result.Tax + result.SetupFee);
        Assert.Equal(result.GrossProfit - result.SellFee - result.BuySetupFee, result.NetProfit);
        Assert.Equal(25d, result.NetProfit); // 27 - 2 - 0, unchanged by the split
        Assert.Equal(27d - 3d * 10d * 0.04 - 3d * 10d * 0.025, result.EstimatedNetProfit, 6);

        // A standard-rate order keeps the fee share of the combined ceiling.
        var posted = TransportCalculator.Calculate(new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            false, true, TimeSpan.FromHours(1), 1, SellChannel: MarketChannel.Order));
        Assert.Equal(4d, posted.SellFee);    // ceil(3 x 10 x 10.5%)
        Assert.Equal(3d, posted.Tax);
        Assert.Equal(1d, posted.SetupFee);
        Assert.Equal(posted.SellFee, posted.Tax + posted.SetupFee);
        Assert.Equal(23d, posted.NetProfit); // 27 - 4 - 0
    }

    // ---- Finding 3: a round-net reject produces no grid row ------------------------------

    [Fact]
    public void Finding3_RoundNetRejectStaysOutOfTheGrid()
    {
        var route = new TransportRoute("A", "B", "T4_CLOTH", 15, 17, 0.3, 1.14, 16,
            false, false, TimeSpan.FromHours(1), 1, TaxRate: 0.04,
            BuyChannel: MarketChannel.Order, SellChannel: MarketChannel.Order);
        var result = TransportCalculator.Calculate(route);

        // The unrounded margin looks fine, but the whole-order ceilings turn it into -1.
        Assert.Equal(1, result.Quantity);
        Assert.Equal(-1d, result.NetProfit);
        Assert.Equal("No net margin", result.RejectReason);

        // The grid's exact guard: Quantity=1 is not enough when the reason is set.
        Assert.False(result.Quantity > 0 && result.RejectReason.Length == 0);

        var vm = Compact(Source("ViewModels", "TransportViewModel.cs"));
        Assert.Contains("if (result.Quantity > 0 && result.RejectReason.Length == 0) results.Add(result);", vm);
        Assert.DoesNotContain("if (result.Quantity > 0) results.Add(result);", vm);
    }

    // ---- Finding 5: the budget clamp compares in decimal above 2^53 --------------------

    [Fact]
    public void Finding5_BudgetClampCatchesTheOneSilverOvershootInDecimal()
    {
        const long quantity = 999_999_999_999_997;
        const long buy = 17;
        const double budget = 16_999_999_999_999_948d;
        const long exactCost = 16_999_999_999_999_949;

        Assert.Equal(exactCost, quantity * buy);
        Assert.Equal(budget, (double)exactCost); // double promotion hides the extra silver
        Assert.True((decimal)quantity * (decimal)buy > (decimal)budget);

        var calculator = Compact(Source("Calc", "TransportCalculator.cs"));
        Assert.Contains("(BigInteger)quantity * unitCostExact > budgetExact", calculator);
        Assert.Contains("new BigInteger(route.Budget)", calculator);
        Assert.DoesNotContain("decimal.Parse", calculator);
        Assert.DoesNotContain("quantity * route.BuyPrice > route.Budget", calculator);

        // The same one-silver overshoot through Calculate with a quantity the int cap
        // allows: buy = budget + 1 rounds to the budget's own double, so the old
        // clamp kept a unit that costs more than the wallet holds.
        var route = new TransportRoute("A", "B", "T4_CLOTH", exactCost, 18_000_000_000_000_000,
            1, 1, budget, true, false, TimeSpan.FromHours(1), 1);
        var result = TransportCalculator.Calculate(route);

        Assert.Equal(0, result.Quantity);
        Assert.False(result.BudgetOk);
    }
}
