using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Upgrade safety for the first launch that creates retention.db. A legacy store holds
/// old events/journal rows from before retention existed; a fresh store holds no old
/// data. The two cases must get different defaults.
/// </summary>
public sealed class MigrationRetentionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task LegacyStoreFirstCreationDefaultsToKeepForeverAndNeverPrunes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-migration-retention-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            // Legacy-shaped store: events and journal already exist, no retention.db.
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));

            await events.AddTradeAsync(new TradeEvent("Alice", "old-session", Now.AddDays(-400),
                "purchase", "T4_CLOTH", 2, 1000, 0));
            await events.AddTradeAsync(new TradeEvent("Alice", "new-session", Now.AddDays(-1),
                "purchase", "T4_CLOTH", 1, 1000, 0));

            await journal.StartSessionAsync("Alice", "old-session", Now.AddDays(-400));
            await journal.CloseSessionAsync("Alice", "old-session", Now.AddDays(-399));
            await journal.AddDetailedAsync(new JournalEntryInput("trade", Now.AddDays(-400),
                "Alice", "old-session", "T4_CLOTH", 1, 1000, 0, "legacy trade"));
            await journal.StartSessionAsync("Alice", "new-session", Now.AddDays(-1));
            await journal.AddDetailedAsync(new JournalEntryInput("trade", Now.AddDays(-1),
                "Alice", "new-session", "T4_CLOTH", 1, 1000, 0, "recent trade"));

            var settingsPath = Path.Combine(root, "retention.db");
            await using var settingsStore = new RetentionSettingsStore(settingsPath);
            Assert.True(settingsStore.WasCreatedNow);
            var loaded = await settingsStore.LoadAsync();
            Assert.False(loaded.KeepForever);
            Assert.Equal(365, loaded.Days);

            RetentionSettings current = loaded;
            var retention = new RetentionService(events, history, journal, () => current);
            current = await retention.ApplyFirstCreationSafetyAsync(
                settingsStore.WasCreatedNow, settingsStore, loaded, Now);

            Assert.True(current.KeepForever);
            Assert.Equal(365, current.Days);
            var persisted = await settingsStore.LoadAsync();
            Assert.True(persisted.KeepForever);
            Assert.Equal(365, persisted.Days);

            // Even if a retention pass runs, the safe default skips it: nothing is deleted.
            await retention.ApplyAsync();
            Assert.Equal(2, (await events.QueryTradesAsync(limit: 0)).Count);
            Assert.Equal(2, (await journal.QueryDetailedAsync(limit: 0)).Count);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FreshStoreFirstCreationKeepsRetentionOnDefault()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-fresh-retention-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));

            // A new install has only recent data, nothing older than the cutoff.
            await events.AddTradeAsync(new TradeEvent("Alice", "s1", Now.AddDays(-1),
                "purchase", "T4_CLOTH", 1, 1000, 0));
            await journal.StartSessionAsync("Alice", "s1", Now.AddDays(-1));
            await journal.AddDetailedAsync(new JournalEntryInput("trade", Now.AddDays(-1),
                "Alice", "s1", "T4_CLOTH", 1, 1000, 0, "recent trade"));

            var settingsPath = Path.Combine(root, "retention.db");
            await using (var settingsStore = new RetentionSettingsStore(settingsPath))
            {
                Assert.True(settingsStore.WasCreatedNow);
                var loaded = await settingsStore.LoadAsync();

                RetentionSettings current = loaded;
                var retention = new RetentionService(events, history, journal, () => current);
                current = await retention.ApplyFirstCreationSafetyAsync(
                    settingsStore.WasCreatedNow, settingsStore, loaded, Now);

                Assert.False(current.KeepForever);
                Assert.Equal(365, current.Days);
                Assert.False((await settingsStore.LoadAsync()).KeepForever);
            }

            // Reopening the file is not a first creation, so the persisted choice stands.
            await using var reopened = new RetentionSettingsStore(settingsPath);
            Assert.False(reopened.WasCreatedNow);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
