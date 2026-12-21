using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// One exact minimal counterexample per audit finding in the transport and laborer
/// calculators. Every input is a literal route/input; no dataset or network is needed
/// beyond the tiny journal fixture used for the laborer overflow case.
/// </summary>
public sealed class PropertyTransportTests
{
    private static TransportRoute Haul(long buy, long sell, double weight, double carry,
        double budget, bool order, double? taxRate = null) =>
        new("A", "B", "T4_CLOTH", buy, sell, weight, carry, budget,
            false, false, TimeSpan.FromHours(1), 1,
            TaxRate: taxRate,
            BuyChannel: order ? MarketChannel.Order : MarketChannel.Instant,
            SellChannel: order ? MarketChannel.Order : MarketChannel.Instant);

    // ---- Finding 1: a whole-order rounding loss must be rejected ------------------------

    [Fact]
    public void Finding1_LosingRouteAfterRoundedFeesIsRejected()
    {
        var result = TransportCalculator.Calculate(Haul(15, 17, 0.3, 1.14, 16,
            order: true, taxRate: 0.04));

        // The unrounded per-unit margin looks fine: 15 x 1.025 = 15.375 < 17 x 0.935 = 15.895.
        Assert.Equal(1, result.Quantity);
        Assert.Equal(2d, result.GrossProfit);
        // Whole-order ceilings: ceil(17 x 4%) + ceil(17 x 2.5%) + ceil(15 x 2.5%) = 1+1+1.
        Assert.Equal(1d, result.Tax);
        Assert.Equal(1d, result.SetupFee);
        Assert.Equal(1d, result.BuySetupFee);
        Assert.Equal(-1d, result.NetProfit);
        Assert.Equal("No net margin", result.RejectReason);

        // The original per-unit case keeps the same reason and a zero quantity.
        var noMargin = TransportCalculator.Calculate(Haul(15, 15, 0.3, 1.14, 16,
            order: true, taxRate: 0.04));
        Assert.Equal("No net margin", noMargin.RejectReason);
        Assert.Equal(0, noMargin.Quantity);
    }

    // ---- Finding 2: a higher sell price must not lower net profit ----------------------

    [Fact]
    public void Finding2_HigherSellPriceNeverLowersNetProfit()
    {
        static TransportResult At(long sell) => TransportCalculator.Calculate(
            new TransportRoute("A", "B", "T4_CLOTH", 15, sell, 0.51, 0.51, 16,
                false, false, TimeSpan.FromHours(1), 1, TaxRate: 0.04,
                BuyChannel: MarketChannel.Order, SellChannel: MarketChannel.Order));

        var low = At(1_000_000);
        var high = At(1_000_001);

        Assert.Equal(1, low.Quantity);
        Assert.Equal(1, high.Quantity);
        // Two ceils used to give ceil(1,000,001 x 4%) + ceil(1,000,001 x 2.5%)
        // = 40,001 + 25,001 = 50,002 and dropped net to 934,983. One combined
        // ceil(1,000,001 x 6.5%) = 65,001 keeps net at 934,984.
        Assert.Equal(934_984d, low.NetProfit);
        Assert.Equal(934_984d, high.NetProfit);
        Assert.True(high.NetProfit >= low.NetProfit);
        // The estimate stays on unrounded fees and still rises with the sell price.
        Assert.Equal(934_984.625d, low.EstimatedNetProfit, 6);
        Assert.Equal(934_985.56d, high.EstimatedNetProfit, 6);
    }

    // ---- Finding 3: the weight cap must not be exceeded by one ulp ---------------------

    [Fact]
    public void Finding3_WeightCapIsNotExceededByOneUlp()
    {
        const double weight = 0.1;
        const double carry = 1.7;
        // floor(1.7 / 0.1) is 17, but 17 x 0.1 = 1.7000000000000002 > 1.7.
        Assert.Equal(1.7000000000000002, 17 * weight);

        var result = TransportCalculator.Calculate(
            Haul(100_000, 1_000_000, weight, carry, budget: 0, order: false));

        Assert.Equal(16, result.Quantity);
        Assert.Equal(1.6d, result.RequiredWeight, 12);
        Assert.True(result.RequiredWeight <= carry);
    }

    // ---- Finding 4: the budget cap must not be exceeded by one ulp ---------------------

    [Fact]
    public void Finding4_BudgetCapIsNotExceededByOneUlp()
    {
        const long buy = 17_982_653;
        const double budget = 11_210_668_765_314_342d;
        // floor(budget / buy) is 623,415,731, but that many units cost one silver too much.
        Assert.Equal(11_210_668_765_314_343L, 623_415_731L * buy);
        Assert.True(623_415_731L * buy > budget);

        var result = TransportCalculator.Calculate(
            Haul(buy, 30_000_000, 1.14, 1e9, budget, order: false));

        Assert.Equal(623_415_730, result.Quantity);
        Assert.True(result.Quantity * (double)buy <= budget);
        Assert.True(result.BudgetOk);
    }

    // ---- Finding 13: laborers x houses must not overflow int ---------------------------

    private static async Task<CraftCatalog> CatalogAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"albionprofit-property-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Items), "[]");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.World), "[]");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.JournalItems),
            """{"weights":{"T4_CLOTH":0.51}}""");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Recipes),
            """{"items":{},"batch":{}}""");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.CraftMeta),
            """{"items":{}}""");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Journals), """
            {"tiers":{"4":{"cap":3600,"npc":2000}},"fpr":{"4":22.5},
             "branches":{"W":{"id":"WARRIOR"}},
             "prices":{
               "T4_JOURNAL_WARRIOR_EMPTY":{"min":5000,"by":{}},
               "T4_JOURNAL_WARRIOR_FULL":{"min":9000,"by":{}}
             }}
            """);
        var options = new DatasetOptions
        {
            DataDirectory = dir,
            Sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [DatasetNames.Items] = "fixture://items",
                [DatasetNames.World] = "fixture://world",
                [DatasetNames.JournalItems] = "fixture://journal-items",
                [DatasetNames.Recipes] = "fixture://recipes",
                [DatasetNames.CraftMeta] = "fixture://craft-meta",
                [DatasetNames.Journals] = "fixture://journals"
            }
        };
        var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), options);
        var items = await ItemCatalog.LoadAsync(repository);
        return await CraftCatalog.LoadAsync(repository, items);
    }

    [Fact]
    public async Task Finding13_WorkerCountDoesNotOverflowInt()
    {
        var data = await CatalogAsync();
        // HouseTier 5 keeps capacity at 3 so all three laborers stay in the count.
        var input = new LaborerInput("WARRIOR", 4, 500, 3, int.MaxValue, 0, "Bridgewatch",
            BedHappiness: 200, TableHappiness: 200, TrophyHappiness: 100,
            HouseTier: 5, PostJournal: true);
        var result = LaborerCalculator.Calculate(input, data);

        const long correctWorkers = 3L * int.MaxValue; // 6,442,450,941
        // Multiplying as int wraps 3 x int.MaxValue to 2,147,483,645.
        Assert.Equal(2_147_483_645, unchecked(3 * int.MaxValue));
        Assert.Equal(18_921d, result.SourcedTotalProfit, 6);
        Assert.Equal(18_921d / correctWorkers, result.SourcedProfitPerLaborer, 12);
        Assert.NotEqual(18_921d / 2_147_483_645d, result.SourcedProfitPerLaborer);
    }
}
