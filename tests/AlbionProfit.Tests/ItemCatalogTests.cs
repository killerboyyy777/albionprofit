using System.Text;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class ItemCatalogTests
{
    private const string AoItems =
        """
        [
          {"UniqueName":"T4_CLOTH","LocalizedNames":{"EN-US":"Fine Cloth"}},
          {"UniqueName":"T4_PLANKS","LocalizedNames":{"EN-US":"Fine Planks"}},
          {"UniqueName":"T4_FIBER","LocalizedNames":{"EN-US":"Flax"}},
          {"UniqueName":"T4_2H_BOW","LocalizedNames":{"EN-US":"Adept's Bow"}}
        ]
        """;

    private const string AoWorld =
        """[{"Index":"Bridgewatch","UniqueName":"Bridgewatch"},{"Index":"Black Market","UniqueName":"Black Market"}]""";

    private const string JournalItems =
        """
        {
          "items":[
            {"id":"T4_2H_BOW","tier":4,"ench":0,"cat":"bow","en":"Adept's Bow",
             "mats":{"T4_PLANKS":32},"iv":512,"j":"HUNTER"}
          ],
          "resval":{"T4_CLOTH":16},
          "arts":[],
          "rawIds":["T4_FIBER"],
          "cons":[],
          "extraMatIds":["QUESTITEM_TOKEN_AVALON"]
        }
        """;

    private static DatasetOptions Options(string directory) => new()
    {
        DataDirectory = directory,
        Sources = new Dictionary<string, string>
        {
            [DatasetNames.Items] = "fixture://items",
            [DatasetNames.World] = "fixture://world",
            [DatasetNames.JournalItems] = "fixture://journal"
        }
    };

    [Fact]
    public async Task ParsesNamesWorldRecipesItemValuesAndMarketableIds()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"albionprofit-catalog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Items), AoItems);
            await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.World), AoWorld);
            await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.JournalItems), JournalItems);

            var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), Options(directory));
            var catalog = await ItemCatalog.LoadAsync(repository);

            Assert.Equal("Fine Cloth", catalog.GetName("T4_CLOTH"));
            Assert.Equal(16, catalog.ItemValues["T4_CLOTH"]);
            Assert.Equal(512, catalog.ItemValues["T4_2H_BOW"]);
            Assert.Equal(32, catalog.Recipes["T4_2H_BOW"].Materials["T4_PLANKS"]);
            Assert.Contains("Bridgewatch", catalog.WorldZones);
            Assert.Contains("T4_CLOTH", catalog.MarketableIds);
            Assert.Contains("T4_2H_BOW", catalog.MarketableIds);
            Assert.DoesNotContain("QUESTITEM_TOKEN_AVALON", catalog.MarketableIds);
            Assert.Equal(4, catalog.Items.Count);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task DownloadsAMissingDatasetOnce()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"albionprofit-catalog-{Guid.NewGuid():N}");
        try
        {
            var options = Options(directory);
            options.Sources = new Dictionary<string, string> { [DatasetNames.World] = "https://example.invalid/world.json" };
            var handler = new StubHttpHandler(AoWorld);
            var repository = new DatasetRepository(new HttpClient(handler), options);

            var first = await repository.GetPathAsync(DatasetNames.World);
            var second = await repository.GetPathAsync(DatasetNames.World);

            Assert.Equal(first, second);
            Assert.True(File.Exists(first));
            Assert.Equal(AoWorld, await File.ReadAllTextAsync(first));
            Assert.Single(handler.Requests);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task LoadsRealBundledDatasetsWhenPresent()
    {
        var directory = new DatasetOptions().DataDirectory;
        if (!File.Exists(Path.Combine(directory, DatasetNames.Items))
            || !File.Exists(Path.Combine(directory, DatasetNames.JournalItems)))
            return; // datasets are gitignored and downloaded on first use; skip on a fresh clone

        var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), new DatasetOptions { DataDirectory = directory });
        var catalog = await ItemCatalog.LoadAsync(repository);

        Assert.True(catalog.MarketableIds.Count > 1000);
        Assert.NotEmpty(catalog.WorldZones);
        Assert.True(catalog.ItemValues.Count > 1000);
    }
}

