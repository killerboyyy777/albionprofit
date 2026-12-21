using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class RemainingCalculatorsTests
{
    private static readonly DateTimeOffset Now = new(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("AlbionProfit.sln");
        }
    }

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
        Assert.Equal(320 * 0.1125, result.NutritionPerUnit, 6);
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

    // Finding 7: one tax rule - the account rate, capped at 4% under Premium.
    [Fact]
    public void TaxResolverUsesAccountRateWithPremiumCapInAllThreeCalculators()
    {
        var account = new AccountSettings { DefaultTaxRate = 0.08 };
        Assert.Equal(0.08, TaxResolver.RateFor(false, account.DefaultTaxRate));
        Assert.Equal(0.04, TaxResolver.RateFor(true, account.DefaultTaxRate));
        // A lower account rate still caps at 4% under Premium; zero is discarded.
        Assert.Equal(0.04, TaxResolver.RateFor(true, 0.03));
        Assert.Equal(0.08, TaxResolver.RateFor(false, 0));
        Assert.Equal(0.08, TransportTax.Clamp(false, 0));

        // The route carries the account rate; a Premium haul taxes at 4%, not 8%.
        var route = new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            true, false, TimeSpan.FromHours(1), 1, TaxRate: account.DefaultTaxRate);
        Assert.Equal(Math.Ceiling(3d * 10 * 0.04), TransportCalculator.Calculate(route).Tax);

        // All three call sites delegate to the one resolver; no local tax constants remain.
        var island = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Calc/IslandCalculator.cs"));
        Assert.Contains("TaxResolver.RateFor(input.Premium, input.TaxRate)", island);
        Assert.DoesNotContain("input.Premium ? 0.04 : 0.08", island);
        var transport = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Calc/TransportCalculator.cs"));
        Assert.Contains("TaxResolver.RateFor(route.Premium, route.TaxRate)", transport);
        var scanner = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/Calc/FlipScanner.cs"));
        Assert.Contains("TaxResolver.RateFor(profile.Premium, account.DefaultTaxRate)", scanner);
        Assert.DoesNotContain("Math.Min(account.DefaultTaxRate, 0.04)", scanner);
    }

    // Finding 8: Premium must not book the 44 h product yield on a 22 h cycle.
    [Fact]
    public void PremiumDoesNotDoubleCountAnimalProducts()
    {
        var prices = new Dictionary<string, long>
        {
            ["T4_FARM_GOAT_BABY"] = 5000,
            ["T4_FARM_GOAT_GROWN"] = 20000,
            ["T4_MILK"] = 100,
            ["T4_MEAT"] = 200
        };
        var input = new IslandInput("T4_FARM_GOAT_BABY", "Bridgewatch", false, 0, 1, 0, prices,
            IslandCity: "Thetford", Premium: false, SellPrices: prices);

        var plain = IslandCalculator.Calculate(input);
        var premium = IslandCalculator.Calculate(input with { Premium = true });

        // Wiki rate is 9 products per 22 h: 18 per 44 h cycle, but 9 per 22 h Premium cycle.
        Assert.Equal(18d, plain.AnimalProductYield, 6);
        Assert.Equal(9d, premium.AnimalProductYield, 6);
        Assert.Equal(2 * plain.CyclesPerDay, premium.CyclesPerDay, 6);
        // Before: 18 products × (24/22) = 19.64 per day (36 per 44 h).
        // After:  9 products × (24/22) =  9.82 per day = 18 × (24/44) for non-Premium.
        Assert.Equal(1800d, plain.AnimalProductRevenue, 6);
        Assert.Equal(900d, premium.AnimalProductRevenue, 6);
        Assert.Equal(18d * (24d / 44d), plain.AnimalProductRevenue * plain.CyclesPerDay / 100d, 6);
        Assert.Equal(plain.AnimalProductRevenue * plain.CyclesPerDay,
            premium.AnimalProductRevenue * premium.CyclesPerDay, 6);
    }

    // Finding 9: the buy-leg setup fee belongs on the buy, not the sale value.
    [Fact]
    public void StabilityReplaySeparatesBuyAndSellSetupRates()
    {
        const double buy = 100d, sell = 114.7d, tax = 0.08d, setup = 0.025d;
        var days = Enumerable.Range(0, 7)
            .Select(index => new PriceDay(Now.AddDays(-index), buy, sell)).ToArray();

        // Correct: sell*(1-tax-sellSetup) - buy*(1+buySetup) > 0.
        Assert.True(sell * (1d - tax - setup) - buy * (1d + setup) > 0);
        var split = StabilityReplay.Replay(buy, sell, tax, days,
            buySetupRate: setup, sellSetupRate: setup);
        Assert.Equal(7, split.ProfitableDays);

        // Old folded rate charged both setups to the sale: negative for the same route.
        Assert.True(sell * (1d - tax - setup - setup) - buy < 0);
        var folded = StabilityReplay.Replay(buy, sell, tax + setup + setup, days);
        Assert.Equal(0, folded.ProfitableDays);

        var vm = File.ReadAllText(Path.Combine(RepoRoot, "src/AlbionProfit.App/ViewModels/FlipperViewModel.cs"));
        Assert.DoesNotContain("var effectiveRate = taxRate + setupRate;", vm);
    }

    // Finding 12: nutrition per unit is item value × 0.1125, not divided by the batch.
    [Fact]
    public async Task NutritionPerUnitIsItemValueTimesStationRate()
    {
        var data = await LoadAsync();
        var result = CookingCalculator.Calculate(Input("T4_POTION_HEAL"), data);

        Assert.Equal(10, result.Batch);
        Assert.Equal(result.Nutrition, result.NutritionPerUnit, 6);
        Assert.Equal(320d * 0.1125, result.NutritionPerUnit, 6);
        Assert.NotEqual(320d * 0.1125 / 10d, result.NutritionPerUnit, 6);
    }

    // Finding 13: the estimate is net of unrounded fees, never gross.
    [Fact]
    public void TransportEstimatedNetProfitIsNetOfUnroundedFees()
    {
        var route = new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            false, true, TimeSpan.FromHours(1), 1);
        var result = TransportCalculator.Calculate(route);

        Assert.Equal(3, result.Quantity);
        Assert.Equal(27d, result.GrossProfit);
        // 3 × 10 × 8% = 2.4 tax, 3 × 10 × 2.5% = 0.75 setup (ceiled to 3 and 1).
        Assert.Equal(27d - 2.4d - 0.75d, result.EstimatedNetProfit, 6);
        Assert.Equal(23d, result.NetProfit);
        Assert.True(result.EstimatedNetProfit < result.GrossProfit);
    }

    // Finding 14: a zero sell price hides offspring/animal-product profit too.
    [Fact]
    public void IslandMissingPricesIncludeTheSellLeg()
    {
        var ids = new[] { "T4_FARM_CHICKEN_BABY", "T3_FARM_CHICKEN_GROWN", "T3_EGG" };
        var prices = ids.ToDictionary(id => id, _ => 100L);
        var sellPrices = new Dictionary<string, long>(prices);
        Assert.Empty(IslandViewModel.MissingPriceIds(ids, prices, sellPrices));

        sellPrices["T3_EGG"] = 0; // buy leg priced, offspring/product sell leg not
        Assert.Equal(new[] { "T3_EGG" }, IslandViewModel.MissingPriceIds(ids, prices, sellPrices));

        sellPrices.Remove("T3_FARM_CHICKEN_GROWN");
        var missing = IslandViewModel.MissingPriceIds(ids, prices, sellPrices);
        Assert.Equal(2, missing.Length);
        Assert.Contains("T3_FARM_CHICKEN_GROWN", missing);
        Assert.Contains("T3_EGG", missing);
    }
}

