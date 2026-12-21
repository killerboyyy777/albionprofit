using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class RemainingCalculatorsTests
{
    private const string AoItems =
        """[{"UniqueName":"T4_POTION_HEAL","LocalizedNames":{"EN-US":"Healing Potion"}},{"UniqueName":"T4_2H_BOW","LocalizedNames":{"EN-US":"Bow"}},{"UniqueName":"T4_RUNE","LocalizedNames":{"EN-US":"Rune"}},{"UniqueName":"T4_SOUL","LocalizedNames":{"EN-US":"Soul"}},{"UniqueName":"T4_RELIC","LocalizedNames":{"EN-US":"Relic"}},{"UniqueName":"T4_PLANKS","LocalizedNames":{"EN-US":"Planks"}},{"UniqueName":"T4_WOOD","LocalizedNames":{"EN-US":"Wood"}}]""";

    private const string JournalItems =
        """
        {"items":[
          {"id":"T4_POTION_HEAL","tier":4,"ench":0,"cat":"potion","mats":{"T4_PLANKS":2},"iv":320,"jb":"M"},
          {"id":"T4_2H_BOW","tier":4,"ench":0,"cat":"bow","mats":{"T4_PLANKS":32},"iv":512,"jb":"H"}
        ],
        "resval":{"T4_PLANKS":16,"T4_WOOD":4}}
        """;

    private const string Recipes =
        """{"items":{"T4_POTION_HEAL":[["T4_PLANKS",2]],"T4_2H_BOW":[["T4_PLANKS",32]],"T4_PLANKS":[["T4_WOOD",2]]},"batch":{"T4_POTION_HEAL":10,"T4_POTION_HEAL@1":5}}""";

    private const string CraftMeta =
        """
        {"items":{
          "T4_POTION_HEAL":{"iv":320,"fc":560,"jb":"M"},
          "T4_2H_BOW":{"iv":512,"fc":1715,"jb":"H"},
          "T4_2H_BOW@1":{"iv":1024,"fc":3001,"ur":["T4_RUNE",384],"jb":"H"},
          "T4_2H_BOW@2":{"iv":2048,"fc":5252,"ur":["T4_SOUL",384],"jb":"H"},
          "T4_2H_BOW@3":{"iv":4096,"fc":9191,"ur":["T4_RELIC",0],"jb":"H"}
        }}
        """;

    private const string Journals =
        """
        {"tiers":{"4":{"cap":3600,"npc":2000}},"fpr":{"4":22.5},
         "branches":{"W":{"id":"WARRIOR","name":"Blacksmith"},"M":{"id":"MAGE","name":"Imbuer"},"H":{"id":"HUNTER","name":"Fletcher"}},
         "prices":{
           "T4_JOURNAL_MAGE_EMPTY":{"min":1000,"by":{}},
           "T4_JOURNAL_MAGE_FULL":{"min":5000,"by":{}},
           "T4_JOURNAL_WARRIOR_EMPTY":{"min":2000,"by":{}},
           "T4_JOURNAL_WARRIOR_FULL":{"min":9000,"by":{}}
         }}
        """;

    private static async Task<CraftCatalog> LoadAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"albionprofit-calc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Items), AoItems);
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.World), "[]");
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.JournalItems), JournalItems);
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Recipes), Recipes);
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.CraftMeta), CraftMeta);
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Journals), Journals);

        var options = new DatasetOptions
        {
            DataDirectory = dir,
            Sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [DatasetNames.Items] = "fixture://items",
                [DatasetNames.World] = "fixture://world",
                [DatasetNames.JournalItems] = "fixture://journal",
                [DatasetNames.Recipes] = "fixture://recipes",
                [DatasetNames.CraftMeta] = "fixture://meta",
                [DatasetNames.Journals] = "fixture://journals"
            }
        };
        var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), options);
        var items = await ItemCatalog.LoadAsync(repository);
        return await CraftCatalog.LoadAsync(repository, items);
    }

    private static CraftInput Input(string id) => new()
    {
        ItemId = id,
        MaterialPrices = new Dictionary<string, long> { ["T4_PLANKS"] = 100, ["T4_WOOD"] = 10 },
        BmBuyPrice = 3000,
        CitySellPrice = 2500
    };

    [Fact]
    public async Task CookingDividesBatchCostAndPricesNutritionPerUnit()
    {
        var data = await LoadAsync();
        var result = CookingCalculator.Calculate(Input("T4_POTION_HEAL"), data);

        Assert.Equal(10, result.Batch);
        Assert.Equal(320 * 0.1125 / 10d, result.NutritionPerUnit, 6);
        Assert.Equal(CraftingCalculator.Calculate(Input("T4_POTION_HEAL"), data).CostPerUnit, result.CostPerUnit, 6);
        var (bmTax, bmSetup) = FlipCalculator.Fees(3000, 0.08, 0);
        Assert.Equal(3000 - bmTax - bmSetup - result.CostPerUnit, result.MarginBm, 6);
        // Default channels are Instant, so the posted-order setup fee does not apply.
        var (cityTax, citySetup) = FlipCalculator.Fees(2500, 0.08, 0);
        Assert.Equal(2500 - cityTax - citySetup - result.CostPerUnit, result.MarginCity, 6);
    }

    [Fact]
    public async Task CookingHandlesMissingIngredientPrices()
    {
        var data = await LoadAsync();
        var result = CookingCalculator.Calculate(Input("T4_POTION_HEAL") with
        {
            MaterialPrices = new Dictionary<string, long>()
        }, data);

        Assert.Equal("T4_PLANKS", result.MissingMaterial); // refined inputs stay as leaves
        // Station fee is charged once on the whole order then divided across the batch.
        Assert.Equal(Math.Ceiling(320 * 0.1125 * 8 / 100d * result.Batch) / result.Batch,
            result.CostPerUnit, 6);
    }

    [Fact]
    public async Task EnchantStepUsesRuneCountAndSalesTax()
    {
        var data = await LoadAsync();
        var prices = new Dictionary<string, long>
        {
            ["T4_2H_BOW"] = 1000,
            ["T4_RUNE"] = 10,
            ["T4_2H_BOW@1"] = 6000
        };

        var step = EnchantCalculator.CalculateStep("T4_2H_BOW", "T4_2H_BOW@1", prices, data, false);

        Assert.True(step.PricesKnown);
        Assert.Equal(384, step.ResourceCount);
        Assert.Equal(3840, step.ResourceCost);
        Assert.Equal(6000 * 0.92 - 1000 - 3840, step.Profit, 6);
    }

    [Fact]
    public async Task EnchantChainHandlesMissingPricesAndZeroQuantities()
    {
        var data = await LoadAsync();
        var incomplete = EnchantCalculator.CalculateChain("T4_2H_BOW",
            new Dictionary<string, long> { ["T4_2H_BOW"] = 1000 }, data, false);
        Assert.Equal(3, incomplete.Steps.Count);
        Assert.All(incomplete.Steps, step => Assert.False(step.PricesKnown));

        var priced = new Dictionary<string, long>
        {
            ["T4_2H_BOW"] = 1000, ["T4_RUNE"] = 10, ["T4_SOUL"] = 20, ["T4_RELIC"] = 30,
            ["T4_2H_BOW@1"] = 6000, ["T4_2H_BOW@2"] = 12000, ["T4_2H_BOW@3"] = 20000
        };
        var chain = EnchantCalculator.CalculateChain("T4_2H_BOW", priced, data, false);
        Assert.Equal(3, chain.Steps.Count);
        Assert.Equal(0, chain.Steps[2].ResourceCost); // zero-count requirement
        Assert.True(chain.TotalCost > 0);
        Assert.Equal(20000 * 0.92 - chain.TotalCost, chain.TotalProfit, 6);
    }

    [Fact]
    public async Task LaborerProfitUsesFameCapacityAndJournalSpread()
    {
        var data = await LoadAsync();
        var input = new AlbionProfit.App.Calc.LaborerInput("WARRIOR", 4, 500, 4, 2, 100, "Bridgewatch");

        var result = LaborerCalculator.Calculate(input, data);

        Assert.True(result.PricesKnown);
        Assert.Equal(22.5, result.FamePerResource);
        Assert.Equal(11250, result.DailyFame);
        Assert.Equal(3, result.BooksPerDay);
        Assert.Equal(20900, result.ProfitPerLaborer); // 3 * (9000 - 2000) - 100
        Assert.Equal(83600, result.ProfitPerHouse);
        Assert.Equal(167200, result.TotalProfit);
    }

    [Fact]
    public async Task LaborerHandlesZeroResourcesAndMissingJournalPrices()
    {
        var data = await LoadAsync();
        var zero = LaborerCalculator.Calculate(new AlbionProfit.App.Calc.LaborerInput(
            "MAGE", 4, 0, 1, 1, 100, "Bridgewatch"), data);
        Assert.Equal(0, zero.BooksPerDay);
        Assert.Equal(-100, zero.ProfitPerLaborer);

        var missing = LaborerCalculator.Calculate(new AlbionProfit.App.Calc.LaborerInput(
            "UNKNOWN", 4, 500, 1, 1, 0, "Bridgewatch"), data);
        Assert.False(missing.PricesKnown);
        Assert.Equal(0, missing.TotalProfit);
    }
}

