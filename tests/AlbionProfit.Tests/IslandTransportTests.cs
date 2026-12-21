using AlbionProfit.App.Calc;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class IslandTransportTests
{
    private static IReadOnlyDictionary<string, long> Prices => new Dictionary<string, long>
    {
        ["T3_FARM_WHEAT_SEED"] = 100,
        ["T3_WHEAT"] = 200,
        ["T4_FARM_OX_BABY"] = 8000,
        ["T4_FARM_OX_GROWN"] = 10000
    };

    private static double NetProceeds(long gross)
    {
        var (tax, setup) = FlipCalculator.Fees(gross, 0.08, 0.025);
        return gross - tax - setup;
    }

    [Fact]
    public void CropYieldUsesSpecBonusWateringAndIslandSize()
    {
        var result = IslandCalculator.Calculate(new IslandInput(
            "T3_FARM_WHEAT_SEED", "Bridgewatch", Watered: true, FarmingSpec: 20,
            Plots: 3, FocusPool: 30_000, Prices));

        Assert.True(result.PricesKnown);
        Assert.True(result.FocusAvailable);
        // Nine plants per plot, charged on every plot; wheat's bonus city is Martlock,
        // so Bridgewatch gets no +10% and focus moves to the seed return.
        // At spec 20 watering costs 1000 - 875 * 20/100 = 825 focus per plant.
        Assert.Equal(IslandCalculator.WaterFocusPerPlant(20) * IslandCalculator.PlantsPerPlot * 3, result.FocusCost, 6);
        // Farming spec no longer multiplies produce; it only drives watering focus.
        Assert.Equal(4.5 * IslandCalculator.PlantsPerPlot, result.Yield, 6);
        Assert.Equal(9 * 100, result.SeedCost, 6);
        // Watered wheat returns 1.40 seeds per seed (0.60 base + 0.80 watering bonus).
        Assert.Equal(NetProceeds((long)(result.Yield * 200)) - 9 * 100 * (1 - 1.40), result.ProfitPerCycle, 6);
        Assert.Equal(result.ProfitPerCycle * 24d / 22d, result.ProfitPerDay, 6);
        Assert.Equal(result.ProfitPerDay * 3, result.TotalIslandProfit, 6);
    }

    [Fact]
    public void MissingPricesAndInsufficientFocusAreHandled()
    {
        var missing = IslandCalculator.Calculate(new IslandInput(
            "T3_FARM_WHEAT_SEED", "Bridgewatch", true, 20, 1, 30_000,
            new Dictionary<string, long>()));
        Assert.False(missing.PricesKnown);
        Assert.Equal(0, missing.ProfitPerDay);

        var noFocus = IslandCalculator.Calculate(new IslandInput(
            "T3_FARM_WHEAT_SEED", "Bridgewatch", true, 0, 1, 0, Prices));
        Assert.False(noFocus.FocusAvailable);
        Assert.Equal(0, noFocus.FocusCost);
        // No +10% in Bridgewatch: wheat is boosted in Martlock.
        Assert.Equal(4.5 * IslandCalculator.PlantsPerPlot, noFocus.Yield, 6);

        var bonusCity = IslandCalculator.Calculate(new IslandInput(
            "T3_FARM_WHEAT_SEED", "Martlock", true, 0, 1, 30_000, Prices, IslandCity: "Martlock"));
        Assert.Equal(4.5 * IslandCalculator.PlantsPerPlot * 1.10, bonusCity.Yield, 6);
    }

    [Fact]
    public void PastureUsesItsLongerGrowthCycle()
    {
        var result = IslandCalculator.Calculate(new IslandInput(
            "T4_FARM_OX_BABY", "Bridgewatch", Watered: false, FarmingSpec: 0,
            Plots: 1, FocusPool: 30_000, Prices));

        Assert.True(result.IsPasture);
        // T4 animals grow in 92h; Premium halves that and doubles cycles/day.
        Assert.Equal(24d / IslandCatalog.GrowthHoursFor(4), result.CyclesPerDay);
        var premium = IslandCalculator.Calculate(new IslandInput(
            "T4_FARM_OX_BABY", "Bridgewatch", Watered: false, FarmingSpec: 0,
            Plots: 1, FocusPool: 30_000, Prices, Premium: true));
        Assert.Equal(2 * result.CyclesPerDay, premium.CyclesPerDay, 6);
        // One grown animal plus separately priced products, offspring and meat.
        Assert.Equal(1, result.Yield, 6);
        Assert.True(result.ProfitPerCycle > 0);
        Assert.Equal(result.ProfitPerCycle * result.CyclesPerDay, result.ProfitPerDay, 6);
    }

    private static TransportRoute Route(long buy = 100, long sell = 200, double weight = 2,
        double carry = 10, double budget = 1000, bool premium = false, bool post = false,
        double hours = 1) =>
        new("Bridgewatch", "Caerleon", "T4_CLOTH", buy, sell, weight, carry, budget,
            premium, post, TimeSpan.FromHours(hours), 1.5);

    [Fact]
    public void TransportRespectsWeightAndBudgetCaps()
    {
        var result = TransportCalculator.Calculate(Route(budget: 250));

        Assert.Equal(2, result.Quantity); // min(10/2, 250/100)
        Assert.Equal(2 * 100, result.GrossProfit);
        Assert.Equal(32, result.Tax); // 2 * 200 * 0.08
        Assert.Equal(0, result.SetupFee);
        Assert.Equal(168, result.NetProfit);
        Assert.Equal(168, result.SilverPerHour);
        Assert.Equal(1.5, result.RiskWeight);
    }

    [Fact]
    public void PremiumAndPostingChangeTaxAndFee()
    {
        var result = TransportCalculator.Calculate(Route(premium: true, post: true));

        Assert.Equal(5, result.Quantity);
        Assert.Equal(40, result.Tax); // 5 * 200 * 0.04
        Assert.Equal(25, result.SetupFee); // 5 * 200 * 0.025
        Assert.Equal(435, result.NetProfit);
        Assert.Equal(435, result.SilverPerHour, 6);
    }

    [Fact]
    public void TransportEdgeCasesRejectRatherThanGuess()
    {
        Assert.Equal("Missing price", TransportCalculator.Calculate(Route(sell: 0)).RejectReason);
        Assert.Equal("Unknown weight", TransportCalculator.Calculate(Route(weight: 0)).RejectReason);
        Assert.Equal("No net margin", TransportCalculator.Calculate(Route(sell: 100)).RejectReason);
        var broke = TransportCalculator.Calculate(Route(budget: 50));
        Assert.Equal(0, broke.Quantity);
        Assert.False(broke.BudgetOk);
    }

    // --- sourced transport corrections ---

    [Fact]
    public void TransportReportsRequiredWeightFromRealUnitWeight()
    {
        var result = TransportCalculator.Calculate(Route(weight: 0.51, carry: 5.1));
        Assert.Equal(10, result.Quantity);
        Assert.Equal(10 * 0.51, result.RequiredWeight, 6);
        Assert.Equal(0.51, result.WeightPerUnit, 6);
    }

    [Fact]
    public void TransportRoundsFeesUpOncePerOrder()
    {
        var route = new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            false, true, TimeSpan.FromHours(1), 1);
        var result = TransportCalculator.Calculate(route);
        Assert.Equal(Math.Ceiling(3d * 10 * 0.08), result.Tax);
        Assert.Equal(Math.Ceiling(3d * 10 * 0.025), result.SetupFee);
        Assert.Equal(23, result.NetProfit);
    }

    [Fact]
    public void TransportTaxRateCannotBeZeroOrFreeForm()
    {
        var route = new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            false, false, TimeSpan.FromHours(1), 1, TaxRate: 0);
        Assert.Equal(Math.Ceiling(3d * 10 * 0.08), TransportCalculator.Calculate(route).Tax);
        Assert.Equal(0.08, TransportTax.Clamp(false, 0));
        Assert.Equal(0.04, TransportTax.Clamp(true, 0.08));
    }

    [Fact]
    public void TransportSellChannelOrderChargesTheSetupFee()
    {
        var route = new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            false, false, TimeSpan.FromHours(1), 1, SellChannel: MarketChannel.Order);
        Assert.Equal(Math.Ceiling(3d * 10 * 0.025), TransportCalculator.Calculate(route).SetupFee);
    }
}

