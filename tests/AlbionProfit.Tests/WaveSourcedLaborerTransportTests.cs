using System.Net.Http;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Sourced corrections for the laborer and transport models. One test per corrected
/// value so a regression names the exact game fact that broke.
/// </summary>
public sealed class WaveSourcedLaborerTransportTests
{
    private const string Items = """[]""";
    private const string JournalItems = """{"weights":{"T4_CLOTH":0.51,"T8_CLOTH":2.56}}""";
    private const string Recipes = """{"items":{},"batch":{}}""";
    private const string CraftMeta = """{"items":{}}""";

    private const string Journals = """
        {"tiers":{"4":{"cap":3600,"npc":2000}},"fpr":{"4":22.5},
         "branches":{"W":{"id":"WARRIOR","name":"Blacksmith"}},
         "prices":{
           "T4_JOURNAL_WARRIOR_EMPTY":{"min":5000,"by":{}},
           "T4_JOURNAL_WARRIOR_FULL":{"min":9000,"by":{}}
         }}
        """;

    private static async Task<CraftCatalog> LoadAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"albionprofit-sourced-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, DatasetNames.Items), Items);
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
        var catalog = await ItemCatalog.LoadAsync(repository);
        return await CraftCatalog.LoadAsync(repository, catalog);
    }

    private static LaborerInput Warrior(int laborers = 2, int houses = 1,
        double bed = 200, double table = 200, double trophies = 100,
        bool post = true, bool premium = false) =>
        new("WARRIOR", 4, 500, laborers, houses, 0, "Bridgewatch",
            bed, table, trophies, 4, false, post, premium);

    // --- Laborers ---

    [Fact]
    public void YieldIsHappinessFormulaCappedAt150Percent()
    {
        // The 100 x laborerTier baseline already represents a tier-appropriate
        // bed and table; extra furniture happiness is added on top.
        Assert.Equal(1.0, LaborerModel.YieldFor(4, 4, 0, 0, 0), 6);
        // Every happiness point above 100 x journalTier adds 0.5%, capped at 150%.
        Assert.Equal(1.5, LaborerModel.YieldFor(4, 4, 0, 0, 100), 6);
        Assert.Equal(1.25, LaborerModel.YieldFor(4, 4, 0, 0, 50), 6);
        // A T6 laborer runs a T4 journal at the cap without any extra furniture.
        Assert.Equal(1.5, LaborerModel.YieldFor(6, 4, 0, 0, 0), 6);
    }

    [Fact]
    public void FamePerResourceIncludesDocumentedT2T3Values()
    {
        Assert.Equal(1.5, LaborerModel.FamePerResource[2]);
        Assert.Equal(7.5, LaborerModel.FamePerResource[3]);
        Assert.Equal(22.5, LaborerModel.FamePerResource[4]);
    }

    [Fact]
    public async Task JournalsPerDayAreFractionalAndCappedBy22HourJobs()
    {
        var result = LaborerCalculator.Calculate(Warrior(), await LoadAsync());
        // Fame basis: 500 x 22.5 / 3600 = 3.125, but two laborers do at most
        // 2 x 24/22 = 2.18 journals a day, so the 22h job cap wins.
        Assert.Equal(2d * LaborerModel.JobsPerDay, result.FractionalBooksPerDay, 6);
        Assert.Equal(24d / 22d, result.JobsPerDay, 6);
        Assert.NotEqual((double)result.BooksPerDay, result.FractionalBooksPerDay);
    }

    [Fact]
    public async Task ReturnedResourcesAreWikiBaseTimesYield()
    {
        var result = LaborerCalculator.Calculate(Warrior(), await LoadAsync());
        Assert.Equal(16d, result.BaseReturnPerJournal); // T4 crafting return
        Assert.Equal(1.5, result.Yield);
        Assert.Equal(24d, result.ResourcesPerJournal, 6); // 16 x 150%
    }

    [Fact]
    public void HouseAndGuildHallCapacitiesMatchTierTable()
    {
        Assert.Equal(1, LaborerModel.CapacityFor(2, false));
        Assert.Equal(2, LaborerModel.CapacityFor(3, false));
        Assert.Equal(2, LaborerModel.CapacityFor(4, false));
        Assert.Equal(3, LaborerModel.CapacityFor(5, false));
        Assert.Equal(3, LaborerModel.CapacityFor(8, false));
        Assert.Equal(7, LaborerModel.CapacityFor(4, true));
        Assert.Equal(10, LaborerModel.CapacityFor(6, true));
        Assert.Equal(15, LaborerModel.CapacityFor(8, true));
    }

    [Fact]
    public async Task EmptyJournalCostIsMinOfMarketAndNpc()
    {
        var result = LaborerCalculator.Calculate(Warrior(), await LoadAsync());
        // Market minimum is 5000 but the NPC guarantee is 2000.
        Assert.Equal(2000, result.EmptyPrice);
        Assert.Equal(2000, result.EmptyPriceNpc);
    }

    [Fact]
    public async Task FullJournalSaleTaxAndPostingFeeAreRoundedUpOnce()
    {
        var data = await LoadAsync();
        var posted = LaborerCalculator.Calculate(Warrior(), data);
        var books = posted.FractionalBooksPerDay;
        Assert.Equal(Math.Ceiling(books * 9000 * 0.08), posted.SourcedTax);
        Assert.Equal(Math.Ceiling(books * 9000 * 0.025), posted.SourcedSetupFee);
        Assert.Equal(9000 * (1 - 0.08 - 0.025), posted.FullPriceNet, 6);

        var premium = LaborerCalculator.Calculate(Warrior(premium: true, post: false), data);
        Assert.Equal(Math.Ceiling(books * 9000 * 0.04), premium.SourcedTax);
        Assert.Equal(0, premium.SourcedSetupFee);
    }

    // --- Transport ---

    [Fact]
    public void ExitPriceFollowsGestureLikeFlipScanner()
    {
        // Fill a standing buy order -> best bid; post a sell order -> lowest ask.
        Assert.Equal(90, ChannelPricing.PriceFor(MarketChannel.Instant, false, 100, 90));
        Assert.Equal(100, ChannelPricing.PriceFor(MarketChannel.Order, false, 100, 90));
        // On the buy side: fill an ask instantly, post a bid as an order.
        Assert.Equal(100, ChannelPricing.PriceFor(MarketChannel.Instant, true, 100, 90));
        Assert.Equal(90, ChannelPricing.PriceFor(MarketChannel.Order, true, 100, 90));
    }

    [Fact]
    public void UnitWeightsComeFromTheDatasetNotAConstantOne()
    {
        Assert.Equal(0.51, ItemWeights.KgPerUnit("T4_CLOTH"), 6);
        Assert.Equal(2.56, ItemWeights.KgPerUnit("T8_CLOTH"), 6);
    }

    [Fact]
    public void CarryCapacityIsBasePlusMount()
    {
        Assert.Equal(50d, CarryCapacity.BaseKg);
        Assert.Equal(1503d, CarryCapacity.For("T3 Ox"));
        Assert.Equal(3200d, CarryCapacity.For("T8 Ox"));
        Assert.Equal(22521d, CarryCapacity.For("T8 Mammoth"));
    }

    [Fact]
    public void RequiredWeightIsQuantityTimesRealUnitWeight()
    {
        var route = new TransportRoute("Bridgewatch", "Caerleon", "T4_CLOTH",
            100, 200, 0.51, 5.1, 100_000, false, false, TimeSpan.FromHours(1), 1);
        var result = TransportCalculator.Calculate(route);
        Assert.Equal(10, result.Quantity);
        Assert.Equal(10 * 0.51, result.RequiredWeight, 6);
    }

    [Fact]
    public void EachFeeIsRoundedUpOncePerOrder()
    {
        var route = new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            false, true, TimeSpan.FromHours(1), 1);
        var result = TransportCalculator.Calculate(route);
        Assert.Equal(3, result.Quantity);
        Assert.Equal(Math.Ceiling(3d * 10 * 0.08), result.Tax); // ceil(2.4) = 3
        Assert.Equal(Math.Ceiling(3d * 10 * 0.025), result.SetupFee); // ceil(0.75) = 1
        Assert.Equal(27 - 3 - 1, result.NetProfit);
    }

    [Fact]
    public void TaxRateIsClampedToPremiumOrStandardNeverZero()
    {
        var freeForm = new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            false, false, TimeSpan.FromHours(1), 1, TaxRate: 0);
        Assert.Equal(Math.Ceiling(3d * 10 * 0.08), TransportCalculator.Calculate(freeForm).Tax);

        var premium = new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            true, false, TimeSpan.FromHours(1), 1, TaxRate: 0.08);
        Assert.Equal(Math.Ceiling(3d * 10 * 0.04), TransportCalculator.Calculate(premium).Tax);
    }

    [Fact]
    public void SellChannelOrderAppliesSetupFeeWithoutLegacyFlag()
    {
        var route = new TransportRoute("A", "B", "T4_CLOTH", 1, 10, 1, 3, 1000,
            false, false, TimeSpan.FromHours(1), 1,
            SellChannel: MarketChannel.Order);
        Assert.Equal(Math.Ceiling(3d * 10 * 0.025), TransportCalculator.Calculate(route).SetupFee);
    }
}
