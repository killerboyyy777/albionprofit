using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class CharacterSessionTrackerTests
{
    private static readonly DateTimeOffset When = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private static async Task<ItemCatalog> CatalogAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.Items),
            """
            [
              {"UniqueName":"T4_2H_BOW","LocalizedNames":{"EN-US":"Adept's Bow"}},
              {"UniqueName":"T5_2H_BOW","LocalizedNames":{"EN-US":"Expert's Bow"}}
            ]
            """);
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.World), "[]");
        await File.WriteAllTextAsync(Path.Combine(directory, DatasetNames.JournalItems),
            """
            {"items":[
              {"id":"T4_2H_BOW","tier":4,"ench":0,"cat":"bow","en":"Adept's Bow","mats":{"T4_PLANKS":20},"iv":512},
              {"id":"T5_2H_BOW","tier":5,"ench":0,"cat":"bow","en":"Expert's Bow","mats":{"T5_PLANKS":20},"iv":1024}
            ]}
            """);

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
        return await ItemCatalog.LoadAsync(new DatasetRepository(new HttpClient(new StubHttpHandler("[]")), options));
    }

    [Fact]
    public async Task DetectedSwitchSplitsSessionsStampsEventsAndRefreshesHotSet()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-sessions-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var catalog = await CatalogAsync(Path.Combine(root, "data"));
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveAccountAsync(new AccountSettings());
            await profiles.SaveCharacterAsync(new CharacterProfile
            {
                Name = "Alice", TierCaps = new Dictionary<string, int> { ["weapons"] = 4 },
                SpecLevels = new Dictionary<string, int> { ["weapons"] = 50 }
            });
            await profiles.SaveCharacterAsync(new CharacterProfile
            {
                Name = "Bob", TierCaps = new Dictionary<string, int> { ["weapons"] = 5 },
                SpecLevels = new Dictionary<string, int> { ["weapons"] = 80 }
            });
            await profiles.SetActiveAsync("Alice");
            var state = await profiles.LoadStateAsync();

            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var viewModel = new ProfileViewModel(profiles, state);
            var refreshes = 0;
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => refreshes++);
            await tracker.StartWithCharacterAsync("Alice");

            var before = tracker.Stamp("trade");
            await journal.AddAsync(new NewJournalEntry(When, before.SessionId, "Flipper", "T4_2H_BOW",
                ProfitBasis.Realized, 1, 1000, 900, ""), before.CharacterName, before.SessionId);

            await tracker.DetectedChangeAsync("Bob");

            var after = tracker.Stamp("loot");
            await journal.AddAsync(new NewJournalEntry(When, after.SessionId, "Sniper", "T5_2H_BOW",
                ProfitBasis.Realized, 1, 5000, 4600, ""), after.CharacterName, after.SessionId);

            Assert.Equal("Alice", before.CharacterName);
            Assert.Equal("Bob", after.CharacterName);
            Assert.NotEqual(before.SessionId, after.SessionId);
            Assert.Null(await journal.GetOpenSessionAsync("Alice"));
            Assert.Equal(after.SessionId, await journal.GetOpenSessionAsync("Bob"));
            Assert.Single(await journal.ListAsync(JournalPeriod.All, "all", "Alice"));
            Assert.Single(await journal.ListAsync(JournalPeriod.All, "all", "Bob"));
            Assert.Equal(2, (await journal.ListAsync(JournalPeriod.All, "all")).Count);
            Assert.Equal(100, (await journal.GetSummaryAsync(JournalPeriod.Session, before.SessionId, "Alice")).RealizedProfit);
            Assert.Equal(400, (await journal.GetSummaryAsync(JournalPeriod.Session, after.SessionId, "Bob")).RealizedProfit);
            Assert.Equal("Bob", viewModel.ActiveCharacter?.Name);
            Assert.True(refreshes >= 1);

            var hotSet = ProfileHotSet.Derive(catalog, viewModel.ActiveCharacter!);
            Assert.Contains("T4_2H_BOW", hotSet);
            Assert.Contains("T5_2H_BOW", hotSet);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ManualSelectionWorksUntilADetectedChangeOverridesIt()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-sessions-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            var state = await profiles.LoadStateAsync();
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });

            await tracker.ManualSwitchAsync("Alice");
            Assert.Equal("Alice", tracker.CurrentCharacter);
            Assert.False(tracker.IsCaptureActive);

            await tracker.ManualSwitchAsync("Bob");
            Assert.Equal("Bob", tracker.CurrentCharacter);

            await tracker.DetectedChangeAsync("Alice");
            Assert.Equal("Alice", tracker.CurrentCharacter);
            Assert.True(tracker.IsCaptureActive);
            Assert.Equal("Alice", (await profiles.LoadStateAsync()).Active?.Name);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CapturedCharacterChangeEventIsHandledAutomatically()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-sessions-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            var state = await profiles.LoadStateAsync();
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");

            var source = new ManualCharacterChangeSource();
            var switched = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.CharacterSwitched += (_, e) => switched.TrySetResult(e.CharacterName);
            tracker.ListenTo(source);

            source.Raise("Bob");
            var winner = await Task.WhenAny(switched.Task, Task.Delay(5000));
            Assert.Same(switched.Task, winner);
            Assert.Equal("Bob", await switched.Task);
            Assert.Equal("Bob", tracker.CurrentCharacter);
            Assert.Equal("Bob", viewModel.ActiveCharacter?.Name);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
