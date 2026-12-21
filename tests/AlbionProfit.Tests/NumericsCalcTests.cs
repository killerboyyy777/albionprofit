using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Regression tests for the three numeric/case-sensitivity findings: the transport
/// budget-cap integer overflow, the zero-step enchant chain charging sell fees, and
/// the case-sensitive specialty-city comparison. Each test records the wrong value
/// seen before the fix next to the correct value asserted after it.
/// </summary>
public sealed class NumericsCalcTests
{
    // Finding 1: a large budget must not overflow the quantity cap into int.MinValue.
    [Fact]
    public void LargeBudgetIsClampedBeforeCastingToInt()
    {
        var route = new TransportRoute(
            From: "Bridgewatch", To: "Thetford", ItemId: "T4_CLOTH",
            BuyPrice: 900, SellPrice: 1100, WeightPerUnit: 1, CarryWeight: 10,
            Budget: 1e13, Premium: false, PostSellOrder: false,
            TripTime: TimeSpan.FromHours(1), RiskWeight: 0);

        var result = TransportCalculator.Calculate(route);

        // BEFORE: (int)Math.Floor(1e13 / 900) overflowed to int.MinValue, so
        //         Quantity = -2147483648, Tax = -188978561024, NetProfit = -240518168576.
        // AFTER:  the cap is clamped to int.MaxValue in double, so the weight cap wins.
        Assert.Equal(10, result.Quantity);                 // was -2147483648
        Assert.Equal(880d, result.Tax);                    // was -188978561024; ceil(10*1100*0.08)
        Assert.Equal(1120d, result.NetProfit);             // was -240518168576; 2000 gross - 880 tax
    }

    // Finding 2: a non-enchantable base has no trade, so it must not pay sell fees.
    [Fact]
    public void ZeroStepEnchantChainHasNoFeesAndZeroProfit()
    {
        var data = CraftCatalog.Empty();
        var prices = new Dictionary<string, long> { ["T4_2H_BOW"] = 1000 };

        var chain = EnchantCalculator.CalculateChain("T4_2H_BOW", prices, data, false);

        // BEFORE: steps=0, AllPricesKnown=true, but the base was still "sold":
        //         TotalProfit = 1000 - ceil(1000*0.08) - 1000 = -80.
        // AFTER:  zero steps is a no-op: empty chain, zero profit, base price carried through.
        Assert.Equal("T4_2H_BOW", chain.BaseId);
        Assert.Empty(chain.Steps);                         // was already 0
        Assert.True(chain.AllPricesKnown);                 // base price is known
        Assert.Equal(0d, chain.TotalProfit);               // was -80
        Assert.Equal(1000d, chain.FinalPrice);
    }

    // Finding 3: city specialty matching must ignore case like every other city match.
    [Fact]
    public async Task SpecialtyCityMatchIgnoresCase()
    {
        var (_, craft) = await LoadAsync(NewDir());
        var input = new CraftInput
        {
            ItemId = "T4_2H_BOW",
            Specialty = true,
            City = "lymhurst",
            MaterialPrices = new Dictionary<string, long> { ["T4_PLANKS"] = 100 }
        };

        var result = CraftingCalculator.Calculate(input, craft);

        // BEFORE: Ordinal "Lymhurst" != "lymhurst" -> no +15 specialty -> PB 18.
        // AFTER:  OrdinalIgnoreCase matches -> PB = 18 + 15 = 33.
        Assert.Equal(33, result.ProductionBonus);          // was 18
        Assert.Equal(33d / 133d, result.Rrr, 6);           // was 18d / 118d
    }

    private const string AoItems =
        """[{"UniqueName":"T4_2H_BOW","LocalizedNames":{"EN-US":"Adept's Bow"}},{"UniqueName":"T4_PLANKS","LocalizedNames":{"EN-US":"Fine Planks"}}]""";

    private const string JournalItems =
        """{"items":[{"id":"T4_2H_BOW","tier":4,"ench":0,"cat":"bow","mats":{"T4_PLANKS":32},"iv":512,"jb":"H"}],"resval":{"T4_PLANKS":16}}""";

    private const string Recipes =
        """{"items":{"T4_2H_BOW":[["T4_PLANKS",32]]},"batch":{}}""";

    private const string CraftMeta =
        """{"items":{"T4_2H_BOW":{"iv":512,"bc":"Lymhurst","fc":1715,"jb":"H"}}}""";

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

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"albionprofit-numerics-{Guid.NewGuid():N}");
}
