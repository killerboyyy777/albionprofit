using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Sourced craft/cooking corrections: RRR on every returnable ingredient, batch-scaled
/// and rounded station fees, per-unit consumable focus, the refined-city specialty map,
/// taxed journals, multiplicative setup fees and backfilled cooking metadata.
/// </summary>
public sealed class WaveSourcedCraftTests
{
    private const string AoItems =
        """
        [{"UniqueName":"T4_2H_BOW","LocalizedNames":{"EN-US":"Bow"}},
         {"UniqueName":"T4_CLOTH","LocalizedNames":{"EN-US":"Cloth"}},
         {"UniqueName":"T6_POTION_HEAL","LocalizedNames":{"EN-US":"Heal"}},
         {"UniqueName":"T3_MEAL_PIE","LocalizedNames":{"EN-US":"Pie"}}]
        """;

    private const string JournalItems =
        """
        {"items":[
          {"id":"T4_2H_BOW","tier":4,"ench":0,"cat":"bow","mats":{"T4_PLANKS":32},"iv":512,"jb":"H"},
          {"id":"T4_CLOTH","tier":4,"ench":0,"cat":"cloth","mats":{"T4_PLANKS":200},"iv":16,"jb":"H"},
          {"id":"T6_POTION_HEAL","tier":6,"ench":0,"cat":"potion","iv":3600},
          {"id":"T3_MEAL_PIE","tier":3,"ench":0,"cat":"meal","iv":400},
          {"id":"T7_POTION_ACID","tier":7,"ench":0,"cat":"potion","iv":10080},
          {"id":"T2_POTION_HEAL","tier":2,"ench":0,"cat":"potion","iv":320}
        ],
        "resval":{"T4_PLANKS":16,"T4_WOOD":4,"T3_PLANKS":8,"T6_FOXGLOVE":60,
                  "T5_EGG":10,"T6_ALCOHOL":20,"T7_RARE":500,"T3_FLOUR":20}}
        """;

    // The 3rd element 0 is @maxreturnamount=0: that rare ingredient is never returned.
    private const string Recipes =
        """
        {"items":{
          "T4_2H_BOW":[["T4_PLANKS",32]],
          "T4_PLANKS":[["T4_WOOD",2],["T3_PLANKS",1]],
          "T4_CLOTH":[["T4_PLANKS",200]],
          "T6_POTION_HEAL":[["T6_FOXGLOVE",72],["T5_EGG",18],["T6_ALCOHOL",18]],
          "T7_POTION_ACID":[["T7_RARE",1,0],["T6_FOXGLOVE",72]],
          "T3_MEAL_PIE":[["T3_FLOUR",10]],
          "T2_POTION_HEAL":[["T2_AGARIC",8]]
        },
        "batch":{"T6_POTION_HEAL":5,"T7_POTION_ACID":10,"T3_MEAL_PIE":10,"T2_POTION_HEAL":5}}
        """;

    // No iv on the cooking keys: their values come from journal item values (backfill).
    private const string CraftMeta =
        """
        {"items":{
          "T4_2H_BOW":{"iv":512,"bc":"Lymhurst","fc":1715,"jb":"H"},
          "T4_CLOTH":{"iv":16,"bc":"Lymhurst","fc":400,"jb":"H"},
          "T6_POTION_HEAL":{"fc":600,"jb":"H"},
          "T7_POTION_ACID":{"fc":900,"jb":"H"},
          "T3_MEAL_PIE":{"fc":100,"jb":"H"},
          "T2_POTION_HEAL":{"fc":56,"jb":"H"},
          "T4_CAPE":{"iv":128,"fc":429,"bc":"Brecilien","jb":"T"},
          "T4_BAG":{"iv":256,"fc":858,"bc":"Brecilien","jb":"T"}
        }}
        """;

    private static string Journals(int emptyMin = 1000) =>
        """
        {"tiers":{"4":{"cap":3600,"npc":2000}},"fpr":{"4":22.5},
         "branches":{"H":{"id":"HUNTER","name":"Hunter"}},
         "prices":{
           "T4_JOURNAL_HUNTER_EMPTY":{"min":EMPTY_MIN,"by":{}},
           "T4_JOURNAL_HUNTER_FULL":{"min":5000,"by":{}}
         }}
        """.Replace("EMPTY_MIN", emptyMin.ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);

    private static async Task<CraftCatalog> LoadAsync(string directory, int emptyMin = 1000)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Items), AoItems);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.World), "[]");
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.JournalItems), JournalItems);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Recipes), Recipes);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.CraftMeta), CraftMeta);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Journals), Journals(emptyMin));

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
        return await CraftCatalog.LoadAsync(repository, items);
    }

    private static CraftInput Input(string itemId) => new()
    {
        ItemId = itemId,
        MaterialPrices = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["T4_PLANKS"] = 100, ["T4_WOOD"] = 10, ["T3_PLANKS"] = 5,
            ["T6_FOXGLOVE"] = 100, ["T5_EGG"] = 10, ["T6_ALCOHOL"] = 20,
            ["T7_RARE"] = 1000, ["T3_FLOUR"] = 20, ["T2_AGARIC"] = 10
        },
        BmBuyPrice = 4000,
        CitySellPrice = 3500
    };

    [Fact]
    public async Task EveryReturnableCookingIngredientGetsRrrButMaxReturnZeroDoesNot()
    {
        var craft = await LoadAsync(NewDir());
        var tree = craft.ResolveTree("T7_POTION_ACID");
        Assert.False(Assert.Single(tree, line => line.Id == "T7_RARE").Refundable);
        Assert.True(Assert.Single(tree, line => line.Id == "T6_FOXGLOVE").Refundable);

        var result = CraftingCalculator.Calculate(Input("T7_POTION_ACID"), craft);
        var rrr = 18d / 118d;
        Assert.Equal(1000d + 72d * (1d - rrr) * 100d, result.MaterialCost, 6);
    }

    [Fact]
    public async Task MealsSpecializeInCaerleonAndPotionsInBrecilien()
    {
        var craft = await LoadAsync(NewDir());
        var pie = CraftingCalculator.Calculate(Input("T3_MEAL_PIE") with
        { Specialty = true, City = "Caerleon" }, craft);
        var heal = CraftingCalculator.Calculate(Input("T6_POTION_HEAL") with
        { Specialty = true, City = "Brecilien" }, craft);
        var elsewhere = CraftingCalculator.Calculate(Input("T6_POTION_HEAL") with
        { Specialty = true, City = "Bridgewatch" }, craft);

        Assert.Equal(33, pie.ProductionBonus);
        Assert.Equal(33, heal.ProductionBonus);
        Assert.Equal(18, elsewhere.ProductionBonus);
    }

    [Fact]
    public async Task StationFeeScalesWithBatchRoundsUpOnceAndExemptsT1T2()
    {
        var craft = await LoadAsync(NewDir());
        var potion = CraftingCalculator.Calculate(Input("T6_POTION_HEAL") with { FeePer100Nutrition = 8 }, craft);
        var pie = CraftingCalculator.Calculate(Input("T3_MEAL_PIE") with { FeePer100Nutrition = 7 }, craft);
        var lowTier = CraftingCalculator.Calculate(Input("T2_POTION_HEAL"), craft);

        Assert.Equal(5, potion.Batch);
        Assert.Equal(162d, potion.StationFee, 6); // 3600 × 0.1125 × 8/100 × 5
        Assert.Equal(32d, pie.StationFee, 6);     // 400 × 0.1125 × 7/100 × 10 = 31.5 -> 32
        Assert.Equal(0d, lowTier.StationFee, 6);
        Assert.True(lowTier.FeeKnown); // exempt is not the same as missing item value
    }

    [Fact]
    public async Task FocusIsPerUnitForConsumablesAndEfficiencyIsCapped()
    {
        var craft = await LoadAsync(NewDir());
        var heal = Input("T6_POTION_HEAL") with { Focus = true, SpecLevel = 0 };
        Assert.Equal(3000, CraftingCalculator.FocusCost(craft, heal)); // 600 × batch 5

        var cappedHeal = heal with { SpecLevel = 1000 };
        // One rounding on the order total, not per unit.
        Assert.Equal(Math.Ceiling(600d / Math.Pow(2d, 5.5) * 5),
            CraftingCalculator.FocusCost(craft, cappedHeal));
        Assert.Equal(67, CraftingCalculator.FocusCost(craft, cappedHeal));

        var gear = Input("T4_2H_BOW") with { Focus = true, SpecLevel = 1000 };
        Assert.Equal(Math.Ceiling(1715d / Math.Pow(2d, 4d)), CraftingCalculator.FocusCost(craft, gear));

        var cape = Input("T4_CAPE") with { Focus = true, SpecLevel = 100 };
        var bag = Input("T4_BAG") with { Focus = true, SpecLevel = 100 };
        Assert.Equal(Math.Ceiling(429d / Math.Pow(2d, 3.7)), CraftingCalculator.FocusCost(craft, cape));
        Assert.Equal(Math.Ceiling(858d / Math.Pow(2d, 3.4)), CraftingCalculator.FocusCost(craft, bag));
    }

    [Fact]
    public async Task RefiningFortyUsesTheRawCityForEveryRefinedFamily()
    {
        var craft = await LoadAsync(NewDir());
        var families = new Dictionary<string, string>
        {
            ["T4_PLANKS"] = "Fort Sterling", ["T4_CLOTH"] = "Lymhurst",
            ["T4_STONEBLOCK"] = "Bridgewatch", ["T4_LEATHER"] = "Martlock",
            ["T4_METALBAR"] = "Thetford"
        };
        foreach (var (id, city) in families)
        {
            var atCity = RefiningCalculator.Calculate(Input(id) with { Specialty = true, City = city }, craft);
            var elsewhere = RefiningCalculator.Calculate(Input(id) with { Specialty = true, City = "Caerleon" }, craft);
            Assert.Equal(58, atCity.ProductionBonus);
            Assert.Equal(18, elsewhere.ProductionBonus);
        }
    }

    [Fact]
    public async Task JournalProfitPaysFullJournalTaxAndUsesCheaperEmptyJournal()
    {
        var craft = await LoadAsync(NewDir());
        var instant = CraftingCalculator.Calculate(Input("T4_CLOTH"), craft);
        Assert.Equal(3600d, instant.JournalProfit, 6); // (5000 - 400) - min(1000, 2000)

        var posted = CraftingCalculator.Calculate(Input("T4_CLOTH") with
        {
            Channels = new MarketChannelPair(MarketChannel.Order, MarketChannel.Order)
        }, craft);
        Assert.Equal(3485d, posted.JournalProfit, 6); // (5000 - 400 - 115) - 1000

        var expensiveNpc = await LoadAsync(NewDir(), emptyMin: 3000);
        var npc = CraftingCalculator.Calculate(Input("T4_CLOTH"), expensiveNpc);
        Assert.Equal(2600d, npc.JournalProfit, 6); // (5000 - 400) - min(3000, 2000)
    }

    [Fact]
    public async Task PostedSetupFeeIsMultiplicativeAfterTaxAndRoundedUp()
    {
        var craft = await LoadAsync(NewDir());
        var instant = CraftingCalculator.Calculate(Input("T4_2H_BOW"), craft);
        var posted = CraftingCalculator.Calculate(Input("T4_2H_BOW") with
        {
            Channels = new MarketChannelPair(MarketChannel.Instant, MarketChannel.Order)
        }, craft);

        // City 3500: 8% = 280, then 2.5% of 3220 = 80.5 -> 81 (not 87.5 additive).
        // BM 4000: 8% = 320, then 2.5% of 3680 = 92.
        Assert.Equal(81d, instant.MarginCity - posted.MarginCity, 6);
        Assert.Equal(92d, instant.MarginBm - posted.MarginBm, 6);
    }

    [Fact]
    public async Task MissingT8PotionsBatchesAreBackfilledAndTenUnitLinesSurvive()
    {
        var craft = await LoadAsync(NewDir());
        Assert.Equal(10, craft.Batches["T8_POTION_HEAL"]);
        Assert.Equal(10, craft.Batches["T8_POTION_ENERGY"]);
        Assert.Equal(10, craft.Batches["T7_POTION_ACID"]);
        Assert.Equal(10, craft.Batches["T3_MEAL_PIE"]);

        var directory = new DatasetOptions().DataDirectory;
        var required = new[] { DatasetNames.Recipes, DatasetNames.CraftMeta, DatasetNames.Journals, DatasetNames.Items };
        if (required.All(name => File.Exists(Path.Combine(directory, name))))
        {
            var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")),
                new DatasetOptions { DataDirectory = directory });
            var items = await ItemCatalog.LoadAsync(repository);
            var real = await CraftCatalog.LoadAsync(repository, items);
            Assert.Equal(10, real.Batches["T8_POTION_HEAL"]);
            Assert.Equal(10, real.Batches["T7_POTION_ACID"]);
            Assert.Equal(10, real.Batches["T8_POTION_BERSERK"]);
            Assert.Equal(10, real.Batches["T8_MEAL_STEW"]);
        }
    }

    [Fact]
    public async Task CookingItemValuesAreBackfilledFromItemValues()
    {
        var craft = await LoadAsync(NewDir());
        Assert.Equal(3600d, craft.ItemValues["T6_POTION_HEAL"]);
        Assert.Equal(400d, craft.ItemValues["T3_MEAL_PIE"]);
        Assert.True(CraftingCalculator.Calculate(Input("T6_POTION_HEAL"), craft).FeeKnown);
    }

    [Fact]
    public async Task CookingCalculatorSuppressesMarginsWhenAMaterialPriceIsMissing()
    {
        var craft = await LoadAsync(NewDir());
        var result = CookingCalculator.Calculate(Input("T6_POTION_HEAL") with
        {
            MaterialPrices = new Dictionary<string, long>(StringComparer.Ordinal)
        }, craft);

        Assert.Equal("T6_FOXGLOVE", result.MissingMaterial);
        Assert.Equal(0d, result.MarginCity, 6);
        Assert.Equal(0d, result.MarginBm, 6);
    }

    [Fact]
    public async Task HideoutBonusSplitsGeneralAndQualitySources()
    {
        var craft = await LoadAsync(NewDir());
        var result = CraftingCalculator.Calculate(Input("T3_MEAL_PIE") with
        {
            Specialty = true, City = "Caerleon", Focus = true,
            HideoutBonus = 5, HideoutQualityBonus = 7
        }, craft);

        Assert.Equal(71, result.ProductionBonus); // 5 + 7 + 59, no city specialty in a hideout
    }

    [Fact]
    public void BlackMarketIsNotACraftCity()
    {
        var cities = CraftingCalculator.CraftCities(AodpOptions.DefaultLocations);
        Assert.DoesNotContain(CraftingCalculator.BlackMarketCity, cities);
        Assert.Contains("Caerleon", cities);
    }

    [Fact]
    public void ViewModelsApplyPerCalculatorPreferencesAndShowEstimatedVersusActualBasis()
    {
        var craftVm = Source("ViewModels", "CraftViewModel.cs");
        var cookingVm = Source("ViewModels", "CookingViewModel.cs");
        var craftView = Source("Views", "CraftingView.xaml");
        var cookingView = Source("Views", "CookingView.xaml");

        Assert.Contains("TradePreferences.Channels", craftVm);
        Assert.Contains("TradePreferences.Cities", craftVm);
        Assert.Contains("ChannelPricing.PriceFor", craftVm);
        Assert.Contains("HideoutQualityBonus", craftVm);
        Assert.Contains("BasisLabel", craftVm);

        Assert.Contains("TradePreferences.Channels", cookingVm);
        Assert.Contains("TradePreferences.Cities", cookingVm);
        Assert.Contains("AppServices.Account.DefaultTaxRate", cookingVm);
        Assert.Contains("BasisLabel", cookingVm);

        Assert.Contains("HideoutQualityBonus", craftView);
        Assert.Contains("BasisLabel", craftView);
        Assert.Contains("BasisLabel", cookingView);
    }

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

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"albionprofit-sourced-{Guid.NewGuid():N}");
}
