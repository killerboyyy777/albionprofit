using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound11Tests
{
    [Fact]
    public async Task SwitchingCharactersNotifiesAndRepopulatesMaterialsEditor()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-materials-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new ProfileStore(Path.Combine(root, "profile.db"));
            await store.SaveCharacterAsync(new CharacterProfile
            {
                Name = "Alice", MaterialsOnHand = new Dictionary<string, long> { ["T4_WOOD"] = 10 }
            });
            await store.SaveCharacterAsync(new CharacterProfile
            {
                Name = "Bob", MaterialsOnHand = new Dictionary<string, long> { ["T4_CLOTH"] = 5 }
            });
            var state = await store.LoadStateAsync();
            var alice = state.Characters.Single(character => character.Name == "Alice");
            var bob = state.Characters.Single(character => character.Name == "Bob");
            var viewModel = new ProfileViewModel(store, state);
            viewModel.SetActiveSilently(alice);

            var notified = false;
            viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(viewModel.MaterialsJson)) notified = true;
            };
            viewModel.SetActiveSilently(bob);

            Assert.True(notified);
            Assert.Equal("{\"T4_CLOTH\":5}", viewModel.MaterialsJson);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
