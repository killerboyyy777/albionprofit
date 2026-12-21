using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class CraftingCalculatorTests
{
    private const string AoItems =
        """[{"UniqueName":"T4_2H_BOW","LocalizedNames":{"EN-US":"Adept's Bow"}},{"UniqueName":"T4_CLOTH","LocalizedNames":{"EN-US":"Fine Cloth"}},{"UniqueName":"T4_PLANKS","LocalizedNames":{"EN-US":"Fine Planks"}},{"UniqueName":"T4_WOOD","LocalizedNames":{"EN-US":"Cedar Log"}},{"UniqueName":"T3_PLANKS","LocalizedNames":{"EN-US":"Birch Planks"}}]""";

    private const string JournalItems =
        """
        {"items":[
          {"id":"T4_2H_BOW","tier":4,"ench":0,"cat":"bow","mats":{"T4_PLANKS":32},"iv":512,"jb":"H"},
          {"id":"T4_CLOTH","tier":4,"ench":0,"cat":"cloth","mats":{"T4_PLANKS":200},"iv":16,"jb":"H"}
        ],
        "resval":{"T4_PLANKS":16,"T4_WOOD":4,"T3_PLANKS":8}}
        """;

    private const string Recipes =
        """{"items":{"T4_2H_BOW":[["T4_PLANKS",32]],"T4_CLOTH":[["T4_PLANKS",200]],"T4_PLANKS":[["T4_WOOD",2],["T3_PLANKS",1]]},"batch":{}}""";

    private const string CraftMeta =
        """{"items":{"T4_2H_BOW":{"iv":512,"bc":"Lymhurst","fc":1715,"jb":"H"},"T4_CLOTH":{"iv":16,"bc":"Lymhurst","fc":400,"jb":"H"}}}""";

    private const string Journals =
        """
        {"tiers":{"4":{"cap":3600,"npc":2000}},"fpr":{"4":22.5},
         "branches":{"H":{"id":"HUNTER","name":"Hunter"}},
         "prices":{"T4_JOURNAL_HUNTER_EMPTY":{"min":1000,"by":{}},"T4_JOURNAL_HUNTER_FULL":{"min":5000,"by":{}}}}
        """;

    private static async Task<(ItemCatalog Items, CraftCatalog Craft)> LoadAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Items), AoItems);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.World), "[]");
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.JournalItems), JournalItems);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Recipes), Recipes);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.CraftMeta), CraftMeta);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Journals), Journals);

        var options = new DatasetOptions
        {
            DataDirectory = directory,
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
        return (items, await CraftCatalog.LoadAsync(repository, items));
    }

    private static CraftInput Input(string itemId) => new()
    {
        ItemId = itemId,
        MaterialPrices = new Dictionary<string, long>
        {
            ["T4_PLANKS"] = 100, ["T4_WOOD"] = 10, ["T3_PLANKS"] = 5
        },
        BmBuyPrice = 4000,
        CitySellPrice = 3500
    };

    [Fact]
    public async Task RrrCombinesBaseSpecialtyFocusAndDailyBonus()
    {
        var (_, craft) = await LoadAsync(NewDir());
        var plain = CraftingCalculator.Calculate(Input("T4_2H_BOW") with { Specialty = true, City = "Lymhurst", DailyBonus = 10 }, craft);
        Assert.Equal(43, plain.ProductionBonus);
        Assert.Equal(43d / 143d, plain.Rrr, 6);

        var focused = CraftingCalculator.Calculate(Input("T4_2H_BOW") with { Specialty = true, City = "Lymhurst", Focus = true }, craft);
        Assert.Equal(92, focused.ProductionBonus); // 18 + 15 + 59
        Assert.Equal(92d / 192d, focused.Rrr, 6);

        var hideout = CraftingCalculator.Calculate(Input("T4_2H_BOW") with
        {
            Specialty = true, City = "Lymhurst", Focus = true, HideoutBonus = 5
        }, craft);
        Assert.Equal(64, hideout.ProductionBonus); // hideout replaces 18 and drops city specialty
        Assert.Equal(64d / 164d, hideout.Rrr, 6);
    }

    [Fact]
    public async Task StationFeeUsesItemValueAndNutritionRate()
    {
        var (_, craft) = await LoadAsync(NewDir());
        var result = CraftingCalculator.Calculate(Input("T4_2H_BOW") with { FeePer100Nutrition = 8 }, craft);

        Assert.True(result.FeeKnown);
        // Fee is per unit × batch, rounded up once on the order (4.608 -> 5).
        Assert.Equal(5d, result.StationFee, 6);
    }

    [Fact]
    public async Task FocusCostHalvesAtTenThousandEfficiencyPoints()
    {
        var (_, craft) = await LoadAsync(NewDir());
        var baseInput = Input("T4_2H_BOW") with { Focus = true, SpecLevel = 0 };
        var trained = baseInput with { SpecLevel = 36 }; // 36 * 280 = 10080 FCE

        Assert.Equal(1715, CraftingCalculator.FocusCost(craft, baseInput));
        var ratio = CraftingCalculator.FocusCost(craft, trained) / CraftingCalculator.FocusCost(craft, baseInput);
        Assert.InRange(ratio, 0.49, 0.51);
    }

    [Fact]
    public async Task RecipeTreeExpandsNestedRefundableMaterials()
    {
        var (_, craft) = await LoadAsync(NewDir());
        var tree = craft.ResolveTree("T4_2H_BOW");

        var planks = Assert.Single(tree, line => line.Id == "T4_PLANKS");
        Assert.Equal(32, planks.Count);
        Assert.True(planks.Refundable); // refined inputs get their own RRR at this level
    }

    [Fact]
    public async Task RefiningUsesTheFortyPointSpecialty()
    {
        var (_, craft) = await LoadAsync(NewDir());
        var normal = CraftingCalculator.Calculate(Input("T4_CLOTH") with { Specialty = true, City = "Lymhurst" }, craft);
        var refining = RefiningCalculator.Calculate(Input("T4_CLOTH") with { Specialty = true, City = "Lymhurst" }, craft);

        Assert.Equal(33, normal.ProductionBonus); // 18 + 15
        Assert.Equal(58, refining.ProductionBonus); // 18 + 40
        Assert.True(refining.Rrr > normal.Rrr);
    }

    [Fact]
    public async Task JournalProfitUsesFameCapacityAndJournalPrices()
    {
        var (_, craft) = await LoadAsync(NewDir());
        var result = CraftingCalculator.Calculate(Input("T4_CLOTH"), craft);

        // 200 refundable units * 22.5 fame / 3600 cap = 1 book; full 5000 pays 8%
        // sales tax (400) and the empty journal costs min(1000 market, 2000 NPC).
        Assert.Equal(3600, result.JournalProfit);
    }

    [Fact]
    public async Task LoadsRealBundledCraftDatasetsWhenPresent()
    {
        var directory = new DatasetOptions().DataDirectory;
        var required = new[] { DatasetNames.Recipes, DatasetNames.CraftMeta, DatasetNames.Journals, DatasetNames.Items };
        if (required.Any(name => !File.Exists(Path.Combine(directory, name))))
            return; // craft datasets are gitignored and downloaded on first use; skip on a fresh clone

        var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")),
            new DatasetOptions { DataDirectory = directory });
        var items = await ItemCatalog.LoadAsync(repository);
        var craft = await CraftCatalog.LoadAsync(repository, items);

        Assert.True(craft.Recipes.Count > 1000);
        Assert.True(craft.ItemValues.Count > 1000);
        Assert.True(craft.FocusBase.Count > 1000);
        Assert.NotEmpty(craft.JournalTiers);
        Assert.NotEmpty(craft.JournalByCity);
    }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"albionprofit-craft-{Guid.NewGuid():N}");
}


