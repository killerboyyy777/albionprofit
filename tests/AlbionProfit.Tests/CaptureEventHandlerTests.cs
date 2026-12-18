using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class CaptureEventHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MailAndLootPayloadsParseIntoDomainEvents()
    {
        var trade = TradeEventParser.ParseMailBody("5|T4_CLOTH|5000|1000", "Alice", "s1", Now, "42");
        Assert.NotNull(trade);
        Assert.Equal(5, trade.Quantity);
        Assert.Equal(1000, trade.PricePerUnit);
        Assert.Equal("42", trade.MailId);

        var infos = TradeEventParser.ParseMailInfos(new Dictionary<byte, object>
        {
            [3] = new long[] { 1, 2 },
            [7] = new[] { "sale", "purchase" },
            [11] = new[] { "sale", "purchase" },
            [12] = new long[] { Now.ToUnixTimeMilliseconds(), Now.AddMinutes(-1).ToUnixTimeMilliseconds() }
        });
        Assert.Equal(2, infos.Count);

        var loot = LootEventParser.Parse(new Dictionary<byte, object>
        {
            [1] = "Rat", [2] = "Alice", [4] = "T4_CLOTH", [5] = 3,
            [20] = "Guild", [21] = "Alliance", [22] = "VictimGuild", [23] = "VictimAlliance", [24] = "true"
        }, "Alice", "s1", Now, _ => 100);
        Assert.NotNull(loot);
        Assert.Equal("Alice", loot.LooterName);
        Assert.Equal("Alliance", loot.LooterAlliance);
        Assert.Equal("Rat", loot.VictimName);
        Assert.Equal(300, loot.Value);
        Assert.True(loot.IsGroupLoot);
    }

    [Fact]
    public async Task LootIsDeduplicatedFor120SecondsAndFeedsJournal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-loot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var journalService = new JournalService(journal);
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            var handler = new LootEventHandler(events, journalService, tracker, _ => Task.FromResult(100d));

            var loot = LootEventParser.Parse(new Dictionary<byte, object>
            {
                [1] = "Rat", [2] = "Alice", [4] = "T4_CLOTH", [5] = 2
            }, "stale", "", Now)!;

            var first = await handler.HandleAsync(loot, Now);
            var duplicate = await handler.HandleAsync(loot, Now.AddSeconds(60));
            var later = await handler.HandleAsync(loot, Now.AddSeconds(121));

            Assert.NotNull(first);
            Assert.Null(duplicate);
            Assert.NotNull(later);
            Assert.Equal("Alice", first.Character); // stamped with the active character
            Assert.Equal(tracker.CurrentSessionId, first.SessionId);
            Assert.Equal(200, first.Value);
            Assert.Equal(2, (await journalService.QueryAsync(new JournalFilter(Kind: "loot"))).Count);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TradeHandlerStampsActiveCharacterAndFeedsRealizedPnl()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-trade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var journalService = new JournalService(journal);
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            await tracker.DetectedChangeAsync("Bob");
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            var handler = new TradeEventHandler(events, journalService, tracker);

            await handler.HandleAsync(new TradeEvent("stale", "stale", Now, "mail", "T4_CLOTH", 5, 1000, 200, "7"));

            var stored = Assert.Single(await events.QueryTradesAsync());
            Assert.Equal("Bob", stored.Character);
            Assert.Equal(tracker.CurrentSessionId, stored.SessionId);
            var entry = Assert.Single(await journalService.QueryAsync(new JournalFilter(Kind: "trade")));
            Assert.Equal("Bob", entry.CharacterId);
            Assert.Equal(4800, entry.RealizedSilver); // 5 * 1000 - 200 tax
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
