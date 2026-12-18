using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class HistoryHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ContainerAndItemDeltaPayloadsParse()
    {
        Assert.Equal("bank-guid", StorageEventParser.ParseContainer(new Dictionary<byte, object> { [1] = "bank-guid" }));
        var delta = StorageEventParser.ParseItemDelta(new Dictionary<byte, object>
        {
            [4] = "T4_WOOD", [5] = 10, [6] = "Bridgewatch"
        });
        Assert.NotNull(delta);
        Assert.Equal(("T4_WOOD", 10L, "Bridgewatch"), delta.Value);
    }

    [Fact]
    public async Task StorageDeltasStampCharacterAndUpdateMaterialsOnHand()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-storage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await using var journalStore = new JournalStore(Path.Combine(root, "journal.db"));
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journalStore, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            var handler = new StorageEventHandler(history, profiles, state, tracker);

            var first = await handler.HandleAsync(new StorageChange("stale", "", Now,
                "bank-guid", "Bridgewatch", "T4_WOOD", 10, 0));
            var second = await handler.HandleAsync(new StorageChange("stale", "", Now.AddMinutes(1),
                "bank-guid", "Bridgewatch", "T4_WOOD", -3, 0));

            Assert.Equal("Alice", first!.Character);
            Assert.Equal(10, first.Balance);
            Assert.Equal(7, second!.Balance);
            Assert.Equal(7, (await profiles.LoadStateAsync()).Active!.MaterialsOnHand["T4_WOOD"]);
            Assert.Equal(2, (await history.QueryStorageAsync("Alice")).Count);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task GatheringAggregationValuationAndJournalFeed()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-gather-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await using var journalStore = new JournalStore(Path.Combine(root, "journal.db"));
            var journal = new JournalService(journalStore);
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journalStore, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            var handler = new GatheringEventHandler(history, journal, tracker, _ => Task.FromResult(10d));

            var parsed = GatheringEventParser.ParseHarvest(new Dictionary<byte, object>
            {
                [4] = "T4_WOOD", [5] = 5, [6] = 2, [7] = 0, [9] = "Forest"
            }, "stale", "", Now)!;
            var stored = await handler.HandleAsync(parsed);

            Assert.Equal("Alice", stored.Character);
            Assert.Equal(tracker.CurrentSessionId, stored.SessionId);
            Assert.Equal(7, stored.Quantity);
            Assert.Equal(70, stored.Value);
            Assert.Equal(4, stored.Tier);
            Assert.Equal("Forest", stored.Zone);

            var rows = await history.QueryGatheringAsync("Alice", tracker.CurrentSessionId, 4);
            Assert.Equal(7, rows.Sum(row => row.Quantity));
            var entry = Assert.Single(await journal.QueryAsync(new JournalFilter(Kind: "gathering")));
            Assert.Equal(70, entry.RealizedSilver);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
