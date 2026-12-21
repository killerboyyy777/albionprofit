using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Catalog name regressions: an explicit null / empty / whitespace localized name must be
/// treated as missing so GetName and ItemInfo.Name always return a non-null fallback.
/// </summary>
public sealed class SweepCatalogTests
{
    private const string AoItems =
        """
        [
          {"UniqueName":"T4_ORE","LocalizedNames":{"EN-US":"Ore","DE-DE":null,"FR-FR":"Minerai"}},
          {"UniqueName":"T5_ORE","LocalizedNames":{"EN-US":"Deep Ore","DE-DE":""}},
          {"UniqueName":"T6_ORE","LocalizedNames":{"EN-US":"Rare Ore","DE-DE":"   "}},
          {"UniqueName":"T7_ORE","LocalizedNames":{"EN-US":null,"DE-DE":null}},
          {"UniqueName":"T8_ORE","LocalizedNames":{"EN-US":"  "}},
          {"UniqueName":"T9_ORE","LocalizedNames":{"EN-US":null}}
        ]
        """;

    private const string JournalItems =
        """
        {
          "items":[
            {"id":"T4_ORE","en":"Ore Journal","iv":100},
            {"id":"T5_ORE","en":"Deep Ore Journal","iv":100},
            {"id":"T6_ORE","en":"Rare Ore Journal","iv":100},
            {"id":"T7_ORE","iv":100},
            {"id":"T8_ORE","en":"Ancient Ore","iv":100}
          ],
          "resval":{},
          "arts":[],
          "rawIds":[],
          "cons":[],
          "extraMatIds":[],
          "farmIds":[]
        }
        """;

    private static async Task<ItemCatalog> LoadCatalogAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"albionprofit-catalog-names-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Items), AoItems);
            await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.World), "[]");
            await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.JournalItems), JournalItems);

            var options = new DatasetOptions
            {
                DataDirectory = directory,
                Sources = new Dictionary<string, string>
                {
                    [DatasetNames.Items] = "fixture://items",
                    [DatasetNames.World] = "fixture://world",
                    [DatasetNames.JournalItems] = "fixture://journal"
                }
            };
            var repository = new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), options);
            return await ItemCatalog.LoadAsync(repository);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task GetNameTreatsNullEmptyAndWhitespaceLocalizedNamesAsMissing()
    {
        var catalog = await LoadCatalogAsync();

        // Explicit null localized value -> fall back to the EN-US name, never null.
        var nullName = catalog.GetName("T4_ORE", "DE-DE");
        Assert.NotNull(nullName);
        Assert.Equal("Ore", nullName);

        // Empty string localized value -> fall back to the EN-US name.
        var emptyName = catalog.GetName("T5_ORE", "DE-DE");
        Assert.NotNull(emptyName);
        Assert.Equal("Deep Ore", emptyName);

        // Whitespace-only localized value -> fall back to the EN-US name.
        var whitespaceName = catalog.GetName("T6_ORE", "DE-DE");
        Assert.NotNull(whitespaceName);
        Assert.Equal("Rare Ore", whitespaceName);
    }

    [Fact]
    public async Task GetNameUsesNormalLocalizedNameWhenPresent()
    {
        var catalog = await LoadCatalogAsync();

        Assert.Equal("Minerai", catalog.GetName("T4_ORE", "FR-FR"));
        Assert.Equal("Ore", catalog.GetName("T4_ORE"));
    }

    [Fact]
    public async Task GetNameFallsBackToIdWhenNoLocalizedOrEnglishName()
    {
        var catalog = await LoadCatalogAsync();

        // EN-US is explicitly null and the journal has no "en" -> ItemInfo.Name is the id.
        var noEnglish = catalog.GetName("T7_ORE", "EN-US");
        Assert.NotNull(noEnglish);
        Assert.Equal("T7_ORE", noEnglish);

        // A null localized value at another locale falls through to the same id fallback.
        var nullOtherLocale = catalog.GetName("T7_ORE", "DE-DE");
        Assert.NotNull(nullOtherLocale);
        Assert.Equal("T7_ORE", nullOtherLocale);

        // An id present in names but not in Items has no ItemInfo to fall back to -> the id.
        var absentFromItems = catalog.GetName("T9_ORE", "EN-US");
        Assert.NotNull(absentFromItems);
        Assert.Equal("T9_ORE", absentFromItems);
    }

    [Fact]
    public async Task ItemInfoNameTreatsNullEmptyAndWhitespaceEnglishNamesAsMissing()
    {
        var catalog = await LoadCatalogAsync();

        // A valid EN-US name wins over the journal "en".
        Assert.Equal("Ore", catalog.Items["T4_ORE"].Name);
        Assert.Equal("Deep Ore", catalog.Items["T5_ORE"].Name);
        Assert.Equal("Rare Ore", catalog.Items["T6_ORE"].Name);

        // Whitespace-only EN-US -> journal "en".
        Assert.Equal("Ancient Ore", catalog.Items["T8_ORE"].Name);

        // Null EN-US with no journal "en" -> the id.
        Assert.Equal("T7_ORE", catalog.Items["T7_ORE"].Name);
    }
}
