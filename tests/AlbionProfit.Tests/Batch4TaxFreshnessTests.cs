using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Batch 4 finding 4 (one authoritative tax rate) and finding 6 (stale Black Market
/// exit bid). Both assertions use a 5% account rate or a 20 h old snapshot, the two
/// cases the old code handled differently across modules.
/// </summary>
public sealed class Batch4TaxFreshnessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found.");
            return dir.FullName;
        }
    }

    private static string ReadCalc(string file) =>
        File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Calc", file));

    // Finding 4: the editable account rate is authoritative in every calculator.
    [Fact]
    public void AccountRateIsAuthoritativeInEveryOwnedCalculator()
    {
        const double accountRate = 0.05;

        // The resolver clamps into the legal band and Premium caps at 4%.
        Assert.Equal(0.05, TaxResolver.RateFor(false, accountRate));
        Assert.Equal(0.04, TaxResolver.RateFor(true, accountRate));
        Assert.Equal(0.04, TaxResolver.RateFor(false, 0.03));
        Assert.Equal(0.08, TaxResolver.RateFor(false, 0));
        Assert.Equal(0.08, TaxResolver.RateFor(false, 0.2));

        // Sniper: 900 * 0.95 - 500 = 355. The old hard-coded 8% gave 328.
        var live = new LiveOrder("T4_CLOTH", "Bridgewatch", 1, 500, 1, 500, Now, "Alice");
        var snipe = SniperCalculator.Evaluate(live, 700, 900, false, ExitGesture.FillBuyOrder,
            now: Now, accountRate: accountRate);
        Assert.True(snipe.IsDeal);
        Assert.Equal(355, snipe.Margin, 6);

        // Flip: ceil(2000 * 0.05) = 100 tax, where the old 8% gave 160.
        var flip = FlipCalculator.Calculate(new FlipInput
        {
            ItemId = "T4_CLOTH", BuyCity = "Bridgewatch", SellCity = "Caerleon",
            BuyPrice = 1000, SellPrice = 2000, TaxRate = accountRate
        });
        Assert.Equal(100, flip.Tax);

        // Enchant: both the step and the chain route through the same resolver.
        var prices = new Dictionary<string, long>
        {
            ["T4_CLOTH"] = 1000,
            ["T4_CLOTH@1"] = 2000
        };
        var catalog = CraftCatalog.Empty();
        var step = EnchantCalculator.CalculateStep("T4_CLOTH", "T4_CLOTH@1", prices, catalog,
            false, accountRate);
        Assert.Equal(900, step.Profit); // 2000 - ceil(2000 * 0.05) - 1000
        var chain = EnchantCalculator.CalculateChain("T4_CLOTH", prices, catalog, false, accountRate);
        // A chain with no enchant steps must not charge sell fees on the base item.
        Assert.Empty(chain.Steps);
        Assert.Equal(0, chain.TotalProfit);

        // Every owned call site delegates instead of keeping a local tax constant.
        Assert.Contains("TaxResolver.RateFor(premium, accountRate)", ReadCalc("SniperCalculator.cs"));
        Assert.Contains("TaxResolver.RateFor(input.Premium, input.TaxRate)", ReadCalc("FlipCalculator.cs"));
        Assert.Contains("TaxResolver.RateFor(input.Premium, input.TaxRate)", ReadCalc("CraftingCalculator.cs"));
        Assert.Contains("TaxResolver.RateFor(premium, taxRate)", ReadCalc("EnchantCalculator.cs"));
        var blackMarket = ReadCalc("BlackMarketScanner.cs");
        Assert.Contains("TaxResolver.RateFor(profile.Premium, taxRateOverride ?? account.DefaultTaxRate)",
            blackMarket);
        Assert.DoesNotContain("Math.Min(account.DefaultTaxRate, 0.04)", blackMarket);
        var laborer = ReadCalc("LaborerCalculator.cs");
        Assert.Contains("TaxResolver.RateFor(input.Premium, input.AccountTaxRate)", laborer);
        Assert.Contains("public const double PremiumTaxRate = TaxResolver.PremiumCap", laborer);
    }

    // Finding 6: a 20 h Black Market bid must not prop up an otherwise fresh snipe.
    [Fact]
    public void FreshBmBidMarksDealStaleBmBidDoesNot()
    {
        var maxAge = TimeSpan.FromHours(2); // AppServices.FlipFilters.MaxPriceAge default
        static MarketQuote Bid(long price, DateTimeOffset at) => new(
            "europe", "T4_CLOTH", "Black Market", 1, 0, null, price, at, at, QuoteSource.Rest, 0);

        var fresh = Bid(900, Now - TimeSpan.FromMinutes(30));
        var stale = Bid(900, Now - TimeSpan.FromHours(20));

        Assert.Equal(900, SniperViewModel.FreshBlackMarketBid(fresh, Now, maxAge));
        Assert.Equal(0, SniperViewModel.FreshBlackMarketBid(stale, Now, maxAge));
        Assert.Equal(0, SniperViewModel.FreshBlackMarketBid(null, Now, maxAge));

        var order = new LiveOrder("T4_CLOTH", "Bridgewatch", 1, 500, 1, 500, Now, "Alice");
        var freshRow = SniperCalculator.Evaluate(order, 700,
            SniperViewModel.FreshBlackMarketBid(fresh, Now, maxAge), false,
            ExitGesture.FillBuyOrder, now: Now);
        var staleRow = SniperCalculator.Evaluate(order, 700,
            SniperViewModel.FreshBlackMarketBid(stale, Now, maxAge), false,
            ExitGesture.FillBuyOrder, now: Now);

        Assert.True(freshRow.IsDeal);
        Assert.Equal(328, freshRow.Margin, 0); // 900 * 0.92 - 500
        Assert.False(staleRow.IsDeal);
        Assert.Equal(0, staleRow.Margin);

        // The view model reads the configured window, not PriceFreshness.
        var vm = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/ViewModels/SniperViewModel.cs"));
        Assert.Contains("var maxAge = AppServices.FlipFilters.MaxPriceAge;", vm);
        Assert.Contains("FreshBlackMarketBid(bm, now, maxAge)", vm);
        Assert.DoesNotContain("PriceFreshness", vm);
    }
}
