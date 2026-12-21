using AlbionProfit.App.Calc;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Wave 9 findings 1-5 and 12: wiki-verified per-tier seed returns (carrot base 0 and watered
/// totals 200/167/140/127/120/113/109/107%), Premium's +100% crop yield, Brecilien's +10% on
/// every crop plot, spec-derived watering focus, and the missing-prices warning occupying its
/// own row in IslandView.xaml instead of overlaying the grid.
/// </summary>
public sealed class Wave9IslandTests
{
    private static readonly string[] FoodCrops =
    [
        "T1_FARM_CARROT_SEED", "T2_FARM_BEAN_SEED", "T3_FARM_WHEAT_SEED", "T4_FARM_TURNIP_SEED",
        "T5_FARM_CABBAGE_SEED", "T6_FARM_POTATO_SEED", "T7_FARM_CORN_SEED", "T8_FARM_PUMPKIN_SEED"
    ];

    private static IReadOnlyDictionary<string, long> Prices => new Dictionary<string, long>
    {
        ["T1_FARM_CARROT_SEED"] = 20,
        ["T1_CARROT"] = 40,
        ["T3_FARM_WHEAT_SEED"] = 100,
        ["T3_WHEAT"] = 200,
        ["T6_FARM_POTATO_SEED"] = 400,
        ["T6_POTATO"] = 800,
        ["T4_FARM_OX_BABY"] = 8000,
        ["T4_FARM_OX_GROWN"] = 10000
    };

    private static IslandResult Run(string id, string islandCity, bool watered = false,
        int spec = 0, int plots = 1, double focusPool = 30_000, bool premium = false) =>
        IslandCalculator.Calculate(new IslandInput(id, islandCity, watered, spec, plots, focusPool,
            Prices, IslandCity: islandCity, Premium: premium));

    // --- Finding 1: T1 carrot has no base seed return ------------------------------------

    [Fact]
    public void CarrotBaseSeedReturnIsZero()
    {
        var carrot = IslandCatalog.Find("T1_FARM_CARROT_SEED")!;
        Assert.Equal(0d, carrot.SeedReturn);
        Assert.Equal(2d, carrot.WateredSeedBonus, 6);
        Assert.Equal(2d, carrot.SeedReturn + carrot.WateredSeedBonus, 6);

        // Dry carrot seeds are consumed; watered carrot seeds come back twice over.
        var dry = Run("T1_FARM_CARROT_SEED", "Lymhurst", watered: false);
        var wet = Run("T1_FARM_CARROT_SEED", "Lymhurst", watered: true);
        Assert.Equal(9 * 20 * 2, wet.ProfitPerCycle - dry.ProfitPerCycle, 6);
    }

    // --- Finding 2: per-tier watered seed returns -----------------------------------------

    [Theory]
    [InlineData(0, 0.00, 2.00)] // T1 carrot
    [InlineData(1, 0.33, 1.67)] // T2 bean
    [InlineData(2, 0.60, 1.40)] // T3 wheat
    [InlineData(3, 0.73, 1.27)] // T4 turnip
    [InlineData(4, 0.80, 1.20)] // T5 cabbage
    [InlineData(5, 0.87, 1.13)] // T6 potato
    [InlineData(6, 0.91, 1.09)] // T7 corn
    [InlineData(7, 0.93, 1.07)] // T8 pumpkin
    public void SeedReturnsMatchTheWikiTable(int tierIndex, double baseReturn, double wateredTotal)
    {
        var activity = IslandCatalog.Find(FoodCrops[tierIndex])!;
        Assert.Equal(tierIndex + 1, activity.Tier);
        Assert.Equal(baseReturn, activity.SeedReturn, 2);
        Assert.Equal(wateredTotal, activity.SeedReturn + activity.WateredSeedBonus, 2);
    }

    [Fact]
    public void WateringBonusUsesTheExactPerTierArray()
    {
        double[] expected = [2.00, 1.3333, 0.80, 0.5333, 0.40, 0.2667, 0.1778, 0.1333];
        for (var i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], IslandCatalog.Find(FoodCrops[i])!.WateredSeedBonus, 4);
    }

    [Fact]
    public void WheatTotalsOneFortyAndPotatoOneThirteen()
    {
        var wheat = IslandCatalog.Find("T3_FARM_WHEAT_SEED")!;
        Assert.Equal(0.60, wheat.SeedReturn, 6);
        Assert.Equal(1.40, wheat.SeedReturn + wheat.WateredSeedBonus, 6);

        var potato = IslandCatalog.Find("T6_FARM_POTATO_SEED")!;
        Assert.Equal(0.87, potato.SeedReturn, 2);
        Assert.Equal(1.13, potato.SeedReturn + potato.WateredSeedBonus, 2);

        // The calculator applies the same totals to the net seed cost.
        var wetWheat = Run("T3_FARM_WHEAT_SEED", "Martlock", watered: true);
        var dryWheat = Run("T3_FARM_WHEAT_SEED", "Martlock", watered: false);
        Assert.Equal(9 * 100 * 0.80, wetWheat.ProfitPerCycle - dryWheat.ProfitPerCycle, 6);

        var wetPotato = Run("T6_FARM_POTATO_SEED", "Martlock", watered: true);
        var dryPotato = Run("T6_FARM_POTATO_SEED", "Martlock", watered: false);
        Assert.Equal(9 * 400 * (4d / 15), wetPotato.ProfitPerCycle - dryPotato.ProfitPerCycle, 6);
    }

    // --- Finding 3: Premium doubles crop yield, not pastures ------------------------------

    [Fact]
    public void PremiumDoublesEveryPlotYieldButNeverAPasture()
    {
        foreach (var id in FoodCrops)
        {
            var plain = Run(id, "Caerleon", premium: false);
            var premium = Run(id, "Caerleon", premium: true);
            Assert.Equal(plain.Yield * 2, premium.Yield, 6);
        }

        var pasture = Run("T4_FARM_OX_BABY", "Caerleon", premium: false);
        var pasturePremium = Run("T4_FARM_OX_BABY", "Caerleon", premium: true);
        Assert.Equal(pasture.Yield, pasturePremium.Yield, 6);
    }

    // --- Finding 4: Brecilien is a bonus city for all crops -------------------------------

    [Fact]
    public void BrecilienGrantsTenPercentToEveryCropPlot()
    {
        const string neutralCity = "Caerleon"; // No food crop's specific bonus city.
        foreach (var id in FoodCrops)
        {
            var elsewhere = Run(id, neutralCity);
            var brecilien = Run(id, "Brecilien");
            Assert.Equal(elsewhere.Yield * 1.10, brecilien.Yield, 6);
        }

        // An existing city bonus still applies once, never stacked with Brecilien.
        var wheatAtHome = Run("T3_FARM_WHEAT_SEED", "Martlock");
        var wheatAtBrecilien = Run("T3_FARM_WHEAT_SEED", "Brecilien");
        Assert.Equal(wheatAtHome.Yield, wheatAtBrecilien.Yield, 6);

        // Pastures keep their activity-specific (empty) city list.
        var pasture = Run("T4_FARM_OX_BABY", neutralCity);
        var pastureAtBrecilien = Run("T4_FARM_OX_BABY", "Brecilien");
        Assert.Equal(pasture.Yield, pastureAtBrecilien.Yield, 6);
    }

    // --- Finding 5: watering focus comes from farming spec -------------------------------

    [Fact]
    public void WaterFocusFallsFrom1000To125WithFarmingSpec()
    {
        Assert.Equal(1000d, IslandCalculator.WaterFocusPerPlant(0), 6);
        Assert.Equal(562.5d, IslandCalculator.WaterFocusPerPlant(50), 6);
        Assert.Equal(125d, IslandCalculator.WaterFocusPerPlant(IslandCalculator.FullFarmingSpec), 6);
        Assert.Equal(1000d, IslandCalculator.WaterFocusPerPlant(-10), 6);  // clamped low
        Assert.Equal(125d, IslandCalculator.WaterFocusPerPlant(500), 6);   // clamped high
    }

    [Fact]
    public void CalculatorChargesSpecDerivedFocusForEveryPlantInEveryPlot()
    {
        var wet = Run("T3_FARM_WHEAT_SEED", "Martlock", watered: true, spec: 20, plots: 3);
        Assert.Equal(825 * IslandCalculator.PlantsPerPlot * 3, wet.FocusCost, 6);
        Assert.True(wet.FocusAvailable);

        var noFocus = Run("T3_FARM_WHEAT_SEED", "Martlock", watered: true, spec: 0,
            plots: 1, focusPool: 8_999);
        Assert.False(noFocus.FocusAvailable);
        Assert.Equal(0, noFocus.FocusCost);

        // Without focus the seed return stays at the 0.60 base, so the result matches dry.
        var dry = Run("T3_FARM_WHEAT_SEED", "Martlock", watered: false, spec: 0);
        Assert.Equal(dry.ProfitPerCycle, noFocus.ProfitPerCycle, 6);
    }

    // --- Finding 12: the warning no longer overlays PlotsGrid ----------------------------

    [Fact]
    public void MissingPricesWarningSitsInItsOwnGridRow()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Views/IslandView.xaml"));
        Assert.Contains("<RowDefinition Height=\"*\" />", xaml);
        Assert.Contains("<RowDefinition Height=\"Auto\" />", xaml);
        Assert.Contains("Grid.Row=\"0\" x:Name=\"PlotsGrid\"", xaml);

        var lines = xaml.Split('\n');
        var warningLine = Array.FindIndex(lines,
            line => line.Contains("Text=\"{Binding MissingPriceText", StringComparison.Ordinal));
        Assert.True(warningLine > 0);
        Assert.Contains("Grid.Row=\"1\"", lines[warningLine - 1]);
        Assert.DoesNotContain("VerticalAlignment=\"Bottom\"", lines[warningLine - 1]);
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
