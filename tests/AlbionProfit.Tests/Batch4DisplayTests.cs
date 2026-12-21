using AlbionProfit.App.Calc;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Batch 4 finding 5. The Optimizer "Actual" column showed a bare number with no
/// statement of which "actual" it was; the Cooking basis label called a raw sum of
/// material unit prices "Estimated buy"; and Cooking bypassed TaxResolver. The fixes
/// are XAML/data-bound display strings with no headless seam for the view, so most
/// assertions read the owned source files. TaxResolver's behaviour is pure and is
/// asserted directly.
/// </summary>
public sealed class Batch4DisplayTests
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

    private static string Read(string relativePath) => File.ReadAllText(Path.Combine(RepoRoot, relativePath));

    private static string Source(params string[] parts) =>
        Read(Path.Combine(new[] { "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    [Fact]
    public void OptimizerActualColumnCarriesProfitBasisAndKeepsHeaderAndSorting()
    {
        var xaml = Source("Views", "OptimizerView.xaml");

        // Header and grid-level sorting are untouched.
        Assert.Contains("Header=\"Actual\"", xaml);
        Assert.Contains("CanUserSortColumns=\"True\"", xaml);
        Assert.Contains("SortMemberPath=\"Opportunity.ActualProfit\"", xaml);

        // The number is still shown; the label now states what "actual" means,
        // either via a ProfitBasis tooltip or by binding ProfitDisplay.
        Assert.Contains("Text=\"{Binding Opportunity.ActualProfit, StringFormat=N0}\"", xaml);
        Assert.True(
            xaml.Contains("ToolTip=\"{Binding Opportunity.ProfitBasis}\"", StringComparison.Ordinal)
            || xaml.Contains("ProfitDisplay", StringComparison.Ordinal),
            "The Actual column must carry ProfitBasis (tooltip) or bind ProfitDisplay.");
    }

    [Fact]
    public void CookingBasisLabelUsesPerUnitCostWithAccurateLabel()
    {
        var vm = Source("ViewModels", "CookingViewModel.cs");

        Assert.Contains("BasisText(actual, Result.CostPerUnit,", vm);
        Assert.DoesNotContain("prices.Values.Sum()", vm);
        Assert.DoesNotContain("estimatedBuy", vm);
        Assert.Contains("Estimated cost {estimatedCost:N0} / sell {estimatedSell:N0}", vm);
        Assert.Contains("ActualProfitBasis.CraftLabel", vm);
    }

    [Fact]
    public void CookingTaxRateRoutesThroughTaxResolver()
    {
        var vm = Source("ViewModels", "CookingViewModel.cs");

        Assert.Contains("TaxResolver.RateFor(AppServices.Premium, AppServices.Account.DefaultTaxRate)", vm);
        Assert.DoesNotContain("TaxRate = AppServices.Account.DefaultTaxRate", vm);
    }

    [Fact]
    public void TaxResolverCoversTheRateCookingNowRoutesThrough()
    {
        Assert.Equal(0.08, TaxResolver.RateFor(false, 0.08), 6);
        Assert.Equal(0.04, TaxResolver.RateFor(true, 0.08), 6);
        Assert.Equal(TaxResolver.StandardRate, TaxResolver.RateFor(false, null), 6);
        Assert.Equal(TaxResolver.PremiumCap, TaxResolver.RateFor(true, null), 6);
    }
}
