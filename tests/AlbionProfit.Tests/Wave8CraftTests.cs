using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Wave 8 craft fixes: a skipped material price must never yield a displayed margin,
/// the selected city must reach journal pricing, and Auto must default to 10%.
/// </summary>
public sealed class Wave8CraftTests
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

    // The full journal is worth 6000 in Lymhurst but only the 5000 minimum elsewhere;
    // the empty journal costs 1200 in Lymhurst against a 1000 minimum elsewhere.
    private const string Journals =
        """
        {"tiers":{"4":{"cap":3600,"npc":2000}},"fpr":{"4":22.5},
         "branches":{"H":{"id":"HUNTER","name":"Hunter"}},
         "prices":{
           "T4_JOURNAL_HUNTER_EMPTY":{"min":1000,"by":{"Lymhurst":1200}},
           "T4_JOURNAL_HUNTER_FULL":{"min":5000,"by":{"Lymhurst":6000}}
         }}
        """;

    private static async Task<CraftCatalog> LoadAsync(string directory)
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
        return await CraftCatalog.LoadAsync(repository, items);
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
    public async Task MissingMaterialSuppressesMarginsButKeepsDiagnostic()
    {
        var craft = await LoadAsync(NewDir());
        var result = CraftingCalculator.Calculate(
            Input("T4_2H_BOW") with { MaterialPrices = new Dictionary<string, long>() }, craft);

        // Before the fix this reported MarginBm = 3675.392 with T4_PLANKS treated as free.
        Assert.Equal("T4_PLANKS", result.MissingMaterial);
        Assert.Equal(0d, result.MarginBm, 6);
        Assert.Equal(0d, result.MarginCity, 6);
    }

    [Fact]
    public async Task JournalCitySelectsPerCityJournalPrices()
    {
        var craft = await LoadAsync(NewDir());
        var input = Input("T4_CLOTH");
        var defaultCity = CraftingCalculator.Calculate(input, craft);
        var lymhurst = CraftingCalculator.Calculate(input with { JournalCity = "Lymhurst" }, craft);

        // Full journal pays 8% sales tax; empty costs min(market, NPC).
        Assert.Equal(3600d, defaultCity.JournalProfit, 6); // (5000 - 400) - 1000
        Assert.Equal(4320d, lymhurst.JournalProfit, 6);    // (6000 - 480) - 1200
        Assert.NotEqual(defaultCity.JournalProfit, lymhurst.JournalProfit);
    }

    [Fact]
    public void DailyBonusAutoDefaultsToZeroAndManualOverrideRemainsAvailable()
    {
        Assert.Equal(0, DailyBonus.Auto(new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero)));
        Assert.Equal(0, DailyBonus.Auto(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero)));
        Assert.Equal(10, DailyBonus.FromSelector("10"));
        Assert.Equal(20, DailyBonus.FromSelector("20"));
    }

    [Fact]
    public void ViewModelsPassSelectedCityIntoJournalPricingAndViewsHideMissingPriceMargins()
    {
        var craftVm = Source("ViewModels", "CraftViewModel.cs");
        var cookingVm = Source("ViewModels", "CookingViewModel.cs");
        var collector = Source("Calc", "OpportunityCollector.cs");
        var craftView = Source("Views", "CraftingView.xaml");
        var cookingView = Source("Views", "CookingView.xaml");

        Assert.Contains("public bool HasMissingPrice", craftVm);
        Assert.Contains("JournalCity = craftCity", craftVm);
        Assert.Contains("JournalCity = city", craftVm);

        Assert.Contains("public bool HasMissingPrice", cookingVm);
        Assert.Contains("JournalCity = city", cookingVm);

        Assert.Contains("CraftInputFor(id, prices, account, city)", collector);
        Assert.Contains("JournalCity = city", collector);

        Assert.Contains("HasMissingPrice", craftView);
        Assert.Contains("HasMissingPrice", cookingView);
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

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"albionprofit-wave8-{Guid.NewGuid():N}");
}
