using AlbionProfit.App.Calc;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class DoabilityFilterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static Opportunity Opportunity() => new("Crafting", "craft", "T8_BOW", "BM", 50, 10, 50,
        1, 1, Now, 1, RequiredSilver: 101, RequiredWeight: 10, RequiredIslandSize: 2,
        RequiredLaborerSlots: 5);

    private static CharacterProfile Profile() => new()
    {
        WalletSilver = 100,
        CarryWeight = 5,
        IslandSize = 0,
        TierCaps = new Dictionary<string, int> { ["weapons"] = 5 }
    };

    [Fact]
    public void EachCriterionHidesIndependentlyWhenEnabled()
    {
        var service = new DoabilityService(id => (8, 0, "weapons"));
        var profile = Profile();

        var affordability = service.Evaluate(Opportunity(), profile, new DoabilityFilters
        {
            Master = true, Affordability = true
        });
        Assert.Equal(new[] { "Not affordable" }, affordability.Reasons);

        var mastery = service.Evaluate(Opportunity(), profile, new DoabilityFilters
        {
            Master = true, CraftMastery = true
        });
        Assert.Equal(new[] { "Craft mastery missing" }, mastery.Reasons);

        var weight = service.Evaluate(Opportunity(), profile, new DoabilityFilters
        {
            Master = true, CarryWeight = true
        });
        Assert.Equal(new[] { "Above carry weight" }, weight.Reasons);

        var island = service.Evaluate(Opportunity(), profile, new DoabilityFilters
        {
            Master = true, IslandSize = true
        });
        Assert.Equal(new[] { "Island too small" }, island.Reasons);

        var slots = service.Evaluate(Opportunity(), profile, new DoabilityFilters
        {
            Master = true, LaborerSlots = true
        });
        Assert.Equal(new[] { "No labourer slot" }, slots.Reasons);

        var refine = service.Evaluate(Opportunity() with { Module = "Refining" }, profile,
            new DoabilityFilters { Master = true, RefineMastery = true });
        Assert.Equal(new[] { "Refining mastery missing" }, refine.Reasons);
    }

    [Fact]
    public void CombinationsAccumulateReasonsAndMasterCanDisableAll()
    {
        var service = new DoabilityService(id => (8, 0, "weapons"));
        var filters = new DoabilityFilters
        {
            Master = true, Affordability = true, CraftMastery = true, CarryWeight = true
        };
        var verdict = service.Evaluate(Opportunity(), Profile(), filters);

        Assert.False(verdict.Allowed);
        Assert.Equal(3, verdict.Reasons.Count);
        Assert.True(service.Evaluate(Opportunity(), Profile(), new DoabilityFilters { Master = false }).Allowed);
        Assert.DoesNotContain(true, new DoabilityFilters().GetType().GetProperties()
            .Where(property => property.Name != "Master")
            .Select(property => (bool)property.GetValue(new DoabilityFilters())!));
    }

    [Fact]
    public async Task FiltersPersistPerCharacter()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-filters-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new ProfileStore(path))
            {
                await store.SaveCharacterAsync(new CharacterProfile
                {
                    Name = "Alice",
                    Filters = new DoabilityFilters { Master = true, Affordability = true }
                });
                await store.SaveCharacterAsync(new CharacterProfile
                {
                    Name = "Bob",
                    Filters = new DoabilityFilters { Master = true, CarryWeight = true }
                });
            }

            await using var reopened = new ProfileStore(path);
            var state = await reopened.LoadStateAsync();
            var alice = state.Characters.Single(character => character.Name == "Alice").Filters;
            var bob = state.Characters.Single(character => character.Name == "Bob").Filters;

            Assert.True(alice.Master);
            Assert.True(alice.Affordability);
            Assert.False(alice.CarryWeight);
            Assert.True(bob.Master);
            Assert.True(bob.CarryWeight);
            Assert.False(bob.Affordability);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
