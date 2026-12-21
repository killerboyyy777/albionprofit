using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Upgrade safety for the first launch that creates retention.db. Any pre-existing
/// data in a retention-managed store marks a legacy upgrade and must default to
/// Keep-forever; only a genuinely empty install keeps the 365-day, retention-on default.
/// </summary>
public sealed class MigrationRetentionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    // SQLite stores milliseconds, so compare against the truncated value the store holds.
    private static DateTimeOffset Ms(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeMilliseconds(value.ToUnixTimeMilliseconds());

    private static async Task SettleJournalAsync(JournalStore journal)
    {
        var rebuild = journal.BucketBuildTask;
        if (rebuild is not null) await rebuild;
    }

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
    public async Task FreshEmptyStoreFirstCreationKeepsRetentionOnDefault()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-fresh-retention-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            await SettleJournalAsync(journal);

            // A genuine new install: every retention-managed store is completely empty.
            var settingsPath = Path.Combine(root, "retention.db");
            await using (var settingsStore = new RetentionSettingsStore(settingsPath))
            {
                Assert.True(settingsStore.WasCreatedNow);
                var loaded = await settingsStore.LoadAsync();
                Assert.False(loaded.KeepForever);
                Assert.Equal(365, loaded.Days);

                var retention = new RetentionService(events, history, journal, () => loaded);
                Assert.False(await retention.HasAnyDataAsync());
                Assert.False(await retention.HasDataOlderThanAsync(Now.AddDays(-365)));

                var current = await retention.ApplyFirstCreationSafetyAsync(
                    settingsStore.WasCreatedNow, settingsStore, loaded, Now);

                Assert.False(current.KeepForever);
                Assert.Equal(365, current.Days);
                Assert.False((await settingsStore.LoadAsync()).KeepForever);
            }

            // Reopening the file is not a first creation, so the persisted choice stands.
            await using var reopened = new RetentionSettingsStore(settingsPath);
            Assert.False(reopened.WasCreatedNow);
            Assert.False((await reopened.LoadAsync()).KeepForever);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Finding 2: age must not decide legacy status. One recent pre-existing row is
    // older than nothing, yet it still means an upgrade and must be protected.
    [Fact]
    public async Task LegacyStoreWithOnlyRecentRowDefaultsToKeepForever()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-recent-legacy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            await SettleJournalAsync(journal);

            // A single row, one day old: nothing is older than the 365-day cutoff.
            await events.AddTradeAsync(new TradeEvent("Alice", "s1", Now.AddDays(-1),
                "purchase", "T4_CLOTH", 1, 1000, 0));

            await using var settingsStore = new RetentionSettingsStore(Path.Combine(root, "retention.db"));
            Assert.True(settingsStore.WasCreatedNow);
            var loaded = await settingsStore.LoadAsync();
            var retention = new RetentionService(events, history, journal, () => loaded);

            Assert.True(await retention.HasAnyDataAsync());
            Assert.False(await retention.HasDataOlderThanAsync(Now.AddDays(-365)),
                "the only row is recent, so an age-based check alone would not protect it");

            var current = await retention.ApplyFirstCreationSafetyAsync(
                settingsStore.WasCreatedNow, settingsStore, loaded, Now);

            Assert.True(current.KeepForever);
            Assert.Equal(365, current.Days);
            Assert.True((await settingsStore.LoadAsync()).KeepForever);

            // The row survives a pass even though it is still inside the retention window.
            await retention.ApplyAsync();
            Assert.Single(await events.QueryTradesAsync(limit: 0));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Finding 7: a throwing legacy check must persist the safe value best-effort,
    // otherwise the next launch falls back to the 365-day default and prunes.
    [Fact]
    public async Task ThrowingLegacyCheckPersistsKeepForeverBestEffort()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-throwing-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            await SettleJournalAsync(journal);
            await events.AddTradeAsync(new TradeEvent("Alice", "s1", Now.AddDays(-1),
                "purchase", "T4_CLOTH", 1, 1000, 0));

            // Disposing the events store makes the read-only check throw when it
            // touches that store, reproducing a failed migration-time inspection.
            await events.DisposeAsync();

            var settings = new FakeRetentionSettingsStore();
            var current = new RetentionSettings(); // KeepForever = false, Days = 365
            var retention = new RetentionService(events, history, journal, () => current);

            var result = await retention.ApplyFirstCreationSafetyAsync(
                wasCreatedNow: true, settings, current, Now);

            Assert.True(result.KeepForever);
            Assert.Equal(365, result.Days);
            Assert.Equal(1, settings.SaveCount);
            Assert.True(settings.Loaded.KeepForever,
                "the safe value must be persisted even though the check threw");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Finding 7 nested catch: even a failing save must not undo this run's safety or
    // crash startup — the in-memory safe value is still returned.
    [Fact]
    public async Task FailedSafeSaveStillReturnsKeepForeverForThisRun()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-failing-save-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            await SettleJournalAsync(journal);
            await events.AddTradeAsync(new TradeEvent("Alice", "s1", Now.AddDays(-1),
                "purchase", "T4_CLOTH", 1, 1000, 0));
            await events.DisposeAsync(); // force the check into its fail-safe branch

            var settings = new FakeRetentionSettingsStore { ThrowOnSave = true };
            var current = new RetentionSettings();
            var retention = new RetentionService(events, history, journal, () => current);

            var result = await retention.ApplyFirstCreationSafetyAsync(
                wasCreatedNow: true, settings, current, Now);

            Assert.True(result.KeepForever);
            // The check threw before the success-path save, so the only save attempt is
            // the best-effort one in the catch; its failure is swallowed, not rethrown.
            Assert.Equal(1, settings.SaveCount);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Finding 8: the read-only MIN queries must find the true minimum across every
    // table of a store without loading any row into a list.
    [Fact]
    public async Task OldestTimestampQueriesReturnMinimumAcrossAllTables()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-oldest-timestamps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            await SettleJournalAsync(journal);

            var tradeAt = Now.AddDays(-400);
            var lootAt = Now.AddDays(-300);
            var storageAt = Now.AddDays(-200);
            var gatherAt = Now.AddDays(-100);
            var journalAt = Now.AddDays(-50);

            await events.AddTradeAsync(new TradeEvent("Alice", "s1", tradeAt,
                "purchase", "T4_CLOTH", 1, 1000, 0));
            await events.AddTradeAsync(new TradeEvent("Alice", "s1", Now.AddDays(-1),
                "purchase", "T4_CLOTH", 1, 1000, 0));
            await events.AddLootAsync(new LootEvent("Alice", "s1", lootAt, "T4_CLOTH", 1,
                "Bob", "", "", "Alice", "", "", false, 100), "fp-1");

            await history.AddStorageAsync(new StorageChange("Alice", "s1", storageAt,
                "Bank", "Bridgewatch", "T4_CLOTH", 1, 1));
            await history.AddGatheringAsync(new GatheringRecord("Alice", "s1", gatherAt,
                "T4_FIBER", 4, 0, 1, "Forest", 10));

            await journal.AddDetailedAsync(new JournalEntryInput("trade", journalAt,
                "Alice", "s1", "T4_CLOTH", 1, 1000, 0, "entry"));
            await journal.AddDetailedAsync(new JournalEntryInput("trade", Now.AddDays(-1),
                "Alice", "s1", "T4_CLOTH", 1, 1000, 0, "recent entry"));

            Assert.Equal(Ms(tradeAt), await events.OldestTimestampAsync());
            Assert.Equal(Ms(storageAt), await history.OldestTimestampAsync());
            Assert.Equal(Ms(journalAt), await journal.OldestTimestampAsync());

            var retention = new RetentionService(events, history, journal, () => new RetentionSettings());
            Assert.True(await retention.HasDataOlderThanAsync(Now.AddDays(-365)));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private sealed class FakeRetentionSettingsStore : IRetentionSettingsStore
    {
        public RetentionSettings Loaded { get; private set; } = new();
        public int SaveCount { get; private set; }
        public bool ThrowOnSave { get; init; }

        public Task<RetentionSettings> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Loaded);

        public Task SaveAsync(RetentionSettings settings, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(settings);
            SaveCount++;
            if (ThrowOnSave) throw new InvalidOperationException("simulated save failure");
            Loaded = new RetentionSettings { Days = settings.Days, KeepForever = settings.KeepForever };
            return Task.CompletedTask;
        }
    }
}
