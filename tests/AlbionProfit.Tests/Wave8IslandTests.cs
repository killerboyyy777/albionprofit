using AlbionProfit.App.Calc;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Wave 8 findings 5-8 and 14: nine plants per plot, focus charged per plot, focus as a
/// seed-return bonus, activity-specific city bonuses, and the active character's Premium.
/// </summary>
public sealed class Wave8IslandTests
{
    private static double NetProceeds(long gross, double taxRate, double setupRate)
    {
        var (tax, setup) = FlipCalculator.Fees(gross, taxRate, setupRate);
        return gross - tax - setup;
    }

    private static IReadOnlyDictionary<string, long> Prices => new Dictionary<string, long>
    {
        ["T1_FARM_CARROT_SEED"] = 20,
        ["T1_CARROT"] = 40,
        ["T2_FARM_BEAN_SEED"] = 50,
        ["T2_BEAN"] = 120,
        ["T3_FARM_WHEAT_SEED"] = 100,
        ["T3_WHEAT"] = 200,
        ["T4_FARM_OX_BABY"] = 8000,
        ["T4_FARM_OX_GROWN"] = 10000
    };

    private static IslandInput Crop(string activityId, string islandCity, bool watered = true,
        int spec = 0, int plots = 1, double focusPool = 30_000, bool premium = false) =>
        new(activityId, islandCity, watered, spec, plots, focusPool, Prices,
            IslandCity: islandCity, Premium: premium);

    // --- Finding 5: one plot holds nine plants ------------------------------------------

    [Fact]
    public void CropYieldAndSeedCostScaleByNinePlantsPerPlot()
    {
        var crop = IslandCalculator.Calculate(Crop("T3_FARM_WHEAT_SEED", "Bridgewatch", watered: false));

        Assert.Equal(4.5 * 9, crop.Yield, 6);
        Assert.Equal(9 * 100, crop.SeedCost, 6);
        Assert.Equal(NetProceeds((long)(4.5 * 9 * 200), 0.08, 0.025) - 9 * 100 * (1 - 0.60),
            crop.ProfitPerCycle, 6);
    }

    [Fact]
    public void PastureStillHoldsOneAnimalPerPlot()
    {
        var pasture = IslandCalculator.Calculate(new IslandInput(
            "T4_FARM_OX_BABY", "Bridgewatch", false, 0, 1, 30_000, Prices));

        Assert.Equal(1, pasture.Yield, 6); // One grown animal; products and offspring are priced separately.
        Assert.Equal(8000, pasture.SeedCost, 6);
    }

    // --- Finding 6: focus is checked against and charged for every plot -----------------

    [Fact]
    public void FocusPoolIsCheckedAgainstAllPlots()
    {
        var enough = IslandCalculator.Calculate(Crop("T3_FARM_WHEAT_SEED", "Bridgewatch", plots: 3, focusPool: 27_000));
        Assert.True(enough.FocusAvailable);
        Assert.Equal(1000 * 9 * 3, enough.FocusCost); // 1000 focus per plant at zero spec.

        // Two plots' 18,000 focus fit in 27,000, but three plots' 27,000 plus one do not.
        var tooLittle = IslandCalculator.Calculate(Crop("T3_FARM_WHEAT_SEED", "Bridgewatch", plots: 3, focusPool: 26_999));
        Assert.False(tooLittle.FocusAvailable);
        Assert.Equal(0, tooLittle.FocusCost);
        // Without focus the base seed return stays at 0.60, not 0.60 + 0.80.
        // The seed-cost remainder shifts by a fraction of a silver when fees round up.
        Assert.InRange(tooLittle.Yield * 200 * (1 - 0.08 - 0.025) - tooLittle.ProfitPerCycle, 360, 361);
    }

    // --- Finding 7: watering adds to seed return, not yield ------------------------------

    [Fact]
    public void FocusBonusGoesToSeedReturnInsteadOfYield()
    {
        var dry = IslandCalculator.Calculate(Crop("T3_FARM_WHEAT_SEED", "Bridgewatch", watered: false));
        var watered = IslandCalculator.Calculate(Crop("T3_FARM_WHEAT_SEED", "Bridgewatch", watered: true));

        Assert.Equal(dry.Yield, watered.Yield, 6);
        Assert.Equal(9 * 100 * 0.80, watered.ProfitPerCycle - dry.ProfitPerCycle, 6);
        Assert.Equal(0d, IslandCatalog.Find("T1_FARM_CARROT_SEED")!.SeedReturn);
        Assert.Equal(0.60, IslandCatalog.Find("T3_FARM_WHEAT_SEED")!.SeedReturn);
    }

    // --- Finding 8: the +10% only applies in the activity's bonus city -------------------

    [Fact]
    public void PlantingBonusRequiresTheActivityBonusCity()
    {
        var wheatHere = IslandCalculator.Calculate(Crop("T3_FARM_WHEAT_SEED", "Bridgewatch", watered: false));
        var wheatBoosted = IslandCalculator.Calculate(Crop("T3_FARM_WHEAT_SEED", "Martlock", watered: false));
        Assert.Equal("Martlock", IslandCatalog.Find("T3_FARM_WHEAT_SEED")!.BonusCity);
        Assert.Equal(4.5 * 9, wheatHere.Yield, 6);
        Assert.Equal(4.5 * 9 * 1.10, wheatBoosted.Yield, 6);

        var beanBoosted = IslandCalculator.Calculate(Crop("T2_FARM_BEAN_SEED", "Bridgewatch", watered: false));
        var beanElsewhere = IslandCalculator.Calculate(Crop("T2_FARM_BEAN_SEED", "Martlock", watered: false));
        Assert.Equal("Bridgewatch", IslandCatalog.Find("T2_FARM_BEAN_SEED")!.BonusCity);
        Assert.Equal(4.5 * 9 * 1.10, beanBoosted.Yield, 6);
        Assert.Equal(4.5 * 9, beanElsewhere.Yield, 6);

        var pasture = IslandCatalog.Find("T4_FARM_OX_BABY")!;
        Assert.Equal("", pasture.BonusCity);
        Assert.Equal(0, pasture.PlantingBonus);
    }

    // --- Finding 14: the active character's Premium drives the sales tax ----------------

    [Fact]
    public void PremiumUsesFourPercentSalesTaxAndDoublesCropYield()
    {
        var noPremium = IslandCalculator.Calculate(Crop("T3_FARM_WHEAT_SEED", "Bridgewatch",
            watered: false));
        var premium = IslandCalculator.Calculate(Crop("T3_FARM_WHEAT_SEED", "Bridgewatch",
            watered: false, premium: true));

        var baseCost = 9 * 100 * (1 - 0.60);
        Assert.Equal(NetProceeds((long)(4.5 * 9 * 200), 0.08, 0.025) - baseCost,
            noPremium.ProfitPerCycle, 6);
        // Premium also adds +100% crop yield, so the doubled yield is taxed at 4%.
        Assert.Equal(NetProceeds((long)(4.5 * 9 * 2 * 200), 0.04, 0.025) - baseCost,
            premium.ProfitPerCycle, 6);
        Assert.Equal(noPremium.Yield * 2, premium.Yield, 6);
    }

    [Fact]
    public void IslandViewModelPassesTheActivePremiumIntoTheCalculator()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/ViewModels/IslandViewModel.cs"));
        Assert.Contains("Premium: AppServices.Premium", source);
    }

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found from " + AppContext.BaseDirectory);
            return dir.FullName;
        }
    }
}
