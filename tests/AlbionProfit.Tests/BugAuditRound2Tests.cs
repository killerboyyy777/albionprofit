using AlbionProfit.App.Capture;
using AlbionProfit.App.Capture.Protocol18;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound2Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CaptureWalletWritesToTheLiveProfileGraph()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-live-wallet-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice", WalletSilver = 1000 });
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            var handler = new WalletHandler(profiles, state, new JournalService(journal), tracker);

            await handler.HandleAsync(new WalletChangedEvent("Alice", 1500, Now));

            Assert.Equal(1500, state.Characters.Single(character => character.Name == "Alice").WalletSilver);
            Assert.Equal(1500, (await profiles.LoadStateAsync()).Active!.WalletSilver);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FormulaLikeNotesRoundTripThroughCsv()
    {
        const string note = "=HYPERLINK(\"http://example\")";
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-formula-{Guid.NewGuid():N}.csv");
        try
        {
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                await service.AddAsync(new JournalEntryInput("trade", Now, "Alice", "s1", "T4_CLOTH", 1, 100, 0, note));
                await service.ExportCsvAsync(path, new JournalFilter());
            }
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                Assert.Equal(1, await service.ImportCsvAsync(path));
                Assert.Equal(note, Assert.Single(await service.QueryAsync(new JournalFilter())).Notes);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void BitPackedBooleanArrayIsNotRejectedByTheElementCap()
    {
        byte[] payload = [(byte) Protocol18Type.BooleanArray, 16, 0xFF, 0xFF];
        var decoded = Assert.IsType<bool[]>(Protocol18Deserializer.Deserialize(payload));
        Assert.Equal(16, decoded.Length);
        Assert.All(decoded, value => Assert.True(value));
    }
}
