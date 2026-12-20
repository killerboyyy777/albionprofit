using System.Reflection;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BroadSweepTests
{
    private const string Items = """
        [
          {"UniqueName":"T4_2H_BOW","LocalizedNames":{"EN-US":"Adept's Bow"}},
          {"UniqueName":"T4_RUNE","LocalizedNames":{"EN-US":"Rune"}},
          {"UniqueName":"T4_FARM_TURNIP_SEED","LocalizedNames":{"EN-US":"Turnip Seed"}},
          {"UniqueName":"T4_POTION_HEAL@3","LocalizedNames":{"EN-US":"Healing Potion"}},
          {"UniqueName":"T4_CAPE_ARENA_BANNER","LocalizedNames":{"EN-US":"Banner"}}
        ]
        """;
    private const string World = """[{"Index":"Bridgewatch","UniqueName":"Bridgewatch"}]""";
    private const string Journal = """
        {
          "items":[
            {"id":"T4_2H_BOW","tier":4,"ench":0,"cat":"bow","en":"Bow","mats":{"T4_PLANKS":32},"iv":512},
            {"id":"T4_CAPE_ARENA_BANNER","tier":4,"ench":0,"cat":"cape","en":"Banner","iv":10}
          ],
          "resval":{"T4_POTION_HEAL@3":100},
          "arts":[], "rawIds":[], "cons":[], "extraMatIds":[],
          "farmIds":["T4_FARM_TURNIP_SEED"]
        }
        """;

    private static DatasetOptions Options(string directory) => new()
    {
        DataDirectory = directory,
        Sources = new Dictionary<string, string>
        {
            [DatasetNames.Items] = "fixture://items",
            [DatasetNames.World] = "fixture://world",
            [DatasetNames.JournalItems] = "fixture://journal",
            [DatasetNames.Recipes] = "fixture://recipes",
            [DatasetNames.CraftMeta] = "fixture://meta",
            [DatasetNames.Journals] = "fixture://journals"
        }
    };

    private static async Task<(ItemCatalog Catalog, CraftCatalog Craft)> LoadCatalogsAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"albionprofit-broad-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Items), Items);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.World), World);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.JournalItems), Journal);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Recipes),
            """{"items":{"T4_CAPE_ARENA_BANNER":[]},"batch":{}}""");
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.CraftMeta), """{"items":{}}""");
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Journals), "{}");
        var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), Options(directory));
        var catalog = await ItemCatalog.LoadAsync(repository);
        var craft = await CraftCatalog.LoadAsync(repository, catalog);
        return (catalog, craft);
    }

    [Fact]
    public async Task ProfileGroupsApplyCapsAndZeroSpecsAreAbsent()
    {
        Assert.Equal("weapons", ProfileCategories.For("bow", "T4_2H_BOW"));
        Assert.Equal("refining", ProfileCategories.For(null, "T4_RUNE"));
        Assert.Equal("island", ProfileCategories.For(null, "T4_FARM_TURNIP_SEED"));

        var (catalog, _) = await LoadCatalogsAsync();
        var profile = new CharacterProfile { Name = "Alice", TierCaps = { ["weapons"] = 3 } };
        Assert.DoesNotContain("T4_2H_BOW", ProfileHotSet.Derive(catalog, profile));

        profile.TierCaps["weapons"] = 8;
        Assert.Contains("T4_2H_BOW", ProfileHotSet.Derive(catalog, profile));
        profile.SpecLevels["weapons"] = 0; // a saved zero must not skip every item
        Assert.Contains("T4_2H_BOW", ProfileHotSet.Derive(catalog, profile));
    }

    [Fact]
    public async Task ModuleRequiredIdsAreMarketableAndAtNEnchantmentIsInferred()
    {
        var (catalog, _) = await LoadCatalogsAsync();
        Assert.Contains("T4_RUNE", catalog.MarketableIds);
        Assert.Contains("T4_FARM_TURNIP_SEED", catalog.MarketableIds);
        Assert.Contains("T4_POTION_HEAL@3", catalog.MarketableIds);
        Assert.Equal(3, catalog.Items["T4_POTION_HEAL@3"].Enchantment);
    }

    [Fact]
    public void MailTypeDeterminesPurchaseOrSale()
    {
        Assert.Equal("purchase", TradeEventParser.MailKind("purchase mail"));
        Assert.Equal("sale", TradeEventParser.MailKind("Sale"));
        Assert.Equal("mail", TradeEventParser.MailKind("system notice"));

        var trade = TradeEventParser.ParseMailBody("5|T4_CLOTH|5000|1000", "Alice", "s1",
            DateTimeOffset.UtcNow, "42", "purchase");
        Assert.NotNull(trade);
        Assert.Equal("purchase", trade.Kind);
    }

    [Fact]
    public async Task PurchaseMailSubtractsSilverFromJournal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-mail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var service = new JournalService(journal);
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            var handler = new TradeEventHandler(events, service, tracker);

            await handler.HandleAsync(new TradeEvent("Alice", "", DateTimeOffset.UtcNow,
                "purchase", "T4_CLOTH", 5, 1000, 0, "42"));

            var summary = await service.SummaryAsync(new JournalFilter());
            Assert.True(summary.Realized < 0);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ArtifactFocusMultiplierIncludesTheMissingSuffixes()
    {
        var method = typeof(CraftingCalculator).GetMethod("FocusMultiplier",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        foreach (var id in new[]
                 { "T8_ARCANESTAFF_MORGANA", "T8_ARCANESTAFF_UNDEAD", "T8_ARCANESTAFF_FEY", "T8_ARCANESTAFF_DRAGON" })
            Assert.Equal(265d, method.Invoke(null, [id]));
    }

    [Fact]
    public async Task StorageBalanceUsesTheRecordedBalanceNotSummedDeltas()
    {
        await using var store = new HistoryStore(":memory:");
        await store.AddStorageAsync(new StorageChange("Alice", "s1", DateTimeOffset.UtcNow,
            "Bank", "Bridgewatch", "T4_CLOTH", -90, 10));
        Assert.Equal(10, await store.GetBalanceAsync("Alice", "T4_CLOTH"));
    }

    [Fact]
    public void SniperGapUsesTheMedianBaselineNotTheBlackMarketPrice()
    {
        var order = new LiveOrder("T4_CLOTH", "Bridgewatch", 1, 80, 5, 50,
            DateTimeOffset.UtcNow.AddMinutes(-1), "Alice");
        var row = SniperCalculator.Evaluate(order, baselineAverage: 100, bmBuy: 200,
            premium: false, exit: ExitGesture.FillBuyOrder);
        Assert.Equal(100, row.BaselineAverage);
        Assert.Equal(-20, row.GapPercent, 6);
    }

    [Fact]
    public async Task EmptyRecipeIsNotItsOwnMaterial()
    {
        var (_, craft) = await LoadCatalogsAsync();
        Assert.Empty(craft.ResolveTree("T4_CAPE_ARENA_BANNER", refining: true));
    }

    [Fact]
    public void CharacterSelectorIsDisabledDuringCapture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var xaml = File.ReadAllText(Path.Combine(dir.FullName, "src", "AlbionProfit.App", "Views", "MainWindow.xaml"));
        Assert.Contains("IsEnabled=\"{Binding CanSwitchCharacter}\"", xaml);
        Assert.NotNull(typeof(MainWindowViewModel).GetProperty("CanSwitchCharacter"));
    }
}
