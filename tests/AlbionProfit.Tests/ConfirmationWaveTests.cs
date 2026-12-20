using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Profile;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class ConfirmationWaveTests
{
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

    private static string View(string name) =>
        File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App", "Views", name));

    [Fact]
    public void DoabilityUsesTheMappedGroupWithoutMappingItAgain()
    {
        Assert.Equal("weapons", ProfileCategories.For("bow", "T8_BOW"));
        Assert.Equal("armor", ProfileCategories.For("bag", "T4_BAG"));
        Assert.Equal("gathering", ProfileCategories.For("tool", "T4_TOOL_SICKLE"));

        var service = new DoabilityService(_ => (8, 0, "weapons"));
        var profile = new CharacterProfile { TierCaps = new Dictionary<string, int> { ["weapons"] = 5 } };
        var verdict = service.Evaluate(
            new Opportunity("Crafting", "craft", "T8_BOW", "Black Market", 10, 1, 10, 1, 1,
                DateTimeOffset.UtcNow, 1),
            profile, new DoabilityFilters { Master = true, CraftMastery = true });
        Assert.Contains("Craft mastery missing", verdict.Reasons);
    }

    [Fact]
    public void MissingPriceStateIsBoundToVisibleProfit()
    {
        var enchanting = View("EnchantingView.xaml");
        Assert.Contains("Binding DataContext.HasMissingPrices, ElementName=Root", enchanting);
        Assert.Contains("Binding HasMissingPrices", enchanting);
        Assert.Contains("Binding MissingPriceText", enchanting);
        Assert.DoesNotContain("Header=\"Profit\" Binding=", enchanting);

        var island = View("IslandView.xaml");
        Assert.Contains("Binding DataContext.HasMissingPrices, ElementName=Root", island);
        Assert.Contains("Binding MissingPriceText", island);
        Assert.DoesNotContain("Header=\"Island total\" Binding=", island);
        Assert.NotNull(typeof(EnchantingViewModel).GetProperty("HasMissingPrices"));
        Assert.NotNull(typeof(IslandViewModel).GetProperty("HasMissingPrices"));
    }

    [Fact]
    public void CraftAndCookingSpecsUseTheProfileGroup()
    {
        var craft = File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App",
            "ViewModels", "CraftViewModel.cs"));
        var cooking = File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App",
            "ViewModels", "CookingViewModel.cs"));
        Assert.Contains("ProfileCategories.For(item?.Category, ItemId)", craft);
        Assert.Contains("ProfileCategories.For(item?.Category, ItemId)", cooking);
    }

    [Fact]
    public void MealsPotionsAndRockMapToTheRightGroups()
    {
        Assert.Equal("consumables", ProfileCategories.For(null, "T4_MEAL_SALAD"));
        Assert.Equal("consumables", ProfileCategories.For(null, "T4_POTION_HEAL"));
        Assert.Equal("gathering", ProfileCategories.For(null, "T4_ROCK"));
        Assert.Equal("refining", ProfileCategories.For(null, "T4_STONEBLOCK"));
    }

    [Fact]
    public async Task StorageBalanceTiesBreakByInsertionOrder()
    {
        await using var store = new HistoryStore(":memory:");
        var at = DateTimeOffset.UtcNow;
        await store.AddStorageAsync(new StorageChange("Alice", "s1", at, "Bank", "Bridgewatch", "T4_CLOTH", 10, 10));
        await store.AddStorageAsync(new StorageChange("Alice", "s1", at, "Bank", "Bridgewatch", "T4_CLOTH", 5, 15));
        Assert.Equal(15, await store.GetBalanceAsync("Alice", "T4_CLOTH"));
    }
}
