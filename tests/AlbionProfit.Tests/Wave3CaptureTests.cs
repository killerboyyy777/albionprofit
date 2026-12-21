using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Wave 3 capture fixes: balance fallback after retention and non-blocking UI marshals.</summary>
public sealed class Wave3CaptureTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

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

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    [Fact]
    public async Task GetBalanceUsesFallbackOnlyWhenNoStoredRowRemains()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-balance-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var history = new HistoryStore(Path.Combine(root, "history.db"),
                (character, item) => character == "Alice" && item == "T4_WOOD" ? 25 : 0);

            // No row: the authoritative MaterialsOnHand value is used.
            Assert.Equal(25, await history.GetBalanceAsync("Alice", "T4_WOOD"));
            Assert.Equal(0, await history.GetBalanceAsync("Alice", "T5_WOOD"));

            await history.AddStorageAsync(new StorageChange("Alice", "s", Now,
                "bank", "Bridgewatch", "T4_WOOD", 3, 28));
            Assert.Equal(28, await history.GetBalanceAsync("Alice", "T4_WOOD"));

            // A stored zero is a real balance fact, not a missing row.
            await history.AddStorageAsync(new StorageChange("Alice", "s", Now.AddMinutes(1),
                "bank", "Bridgewatch", "T4_WOOD", -28, 0));
            Assert.Equal(0, await history.GetBalanceAsync("Alice", "T4_WOOD"));

            // Once retention removes every row, the fallback is consulted again.
            await history.PruneAsync(Now.AddHours(1));
            Assert.Equal(25, await history.GetBalanceAsync("Alice", "T4_WOOD"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task BalanceFallbackCanBeWiredAfterConstruction()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-fallback-wire-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var history = new HistoryStore(Path.Combine(root, "history.db"));
            Assert.Equal(0, await history.GetBalanceAsync("Alice", "T4_WOOD"));

            history.BalanceFallback = (_, item) => item == "T4_WOOD" ? 12 : 0;
            Assert.Equal(12, await history.GetBalanceAsync("Alice", "T4_WOOD"));
            Assert.Equal(0, await history.GetBalanceAsync("Alice", "T5_WOOD"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task StorageHandlerContinuesFromMaterialsOnHandAfterHistoryPruned()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-handler-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            var character = new CharacterProfile { Name = "Alice" };
            character.MaterialsOnHand["T4_WOOD"] = 25;
            await profiles.SaveCharacterAsync(character);
            await using var journalStore = new JournalStore(Path.Combine(root, "journal.db"));
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journalStore, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            await using var history = new HistoryStore(Path.Combine(root, "history.db"),
                (name, item) => state.Characters.FirstOrDefault(c => c.Name == name)
                    ?.MaterialsOnHand.GetValueOrDefault(item) ?? 0);
            var handler = new StorageEventHandler(history, profiles, state, tracker);

            var first = await handler.HandleAsync(new StorageChange("", "", Now,
                "bank", "Bridgewatch", "T4_WOOD", 5, 0));
            Assert.Equal(30, first!.Balance);

            // Retention prunes the only history row; MaterialsOnHand still holds 30.
            await history.PruneAsync(Now.AddDays(400));
            var resumed = await handler.HandleAsync(new StorageChange("", "", Now.AddDays(401),
                "bank", "Bridgewatch", "T4_WOOD", -4, 0));
            Assert.Equal(26, resumed!.Balance);
            Assert.Equal(26, (await profiles.LoadStateAsync()).Active!.MaterialsOnHand["T4_WOOD"]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void CaptureHandlersNeverBlockThePumpOnTheUiDispatcher()
    {
        var capture = Source("Capture", "CaptureHandlers.cs");
        var history = Source("Capture", "HistoryHandlers.cs");

        Assert.DoesNotContain("UiDispatch.Invoke", capture);
        Assert.DoesNotContain("UiDispatch.Invoke", history);
        // Profile mutations now happen synchronously under ProfileStateAccess before
        // saving, so no UI marshalling is needed on the pump at all.
        Assert.DoesNotContain("UiDispatch.BeginInvoke", capture);
        Assert.DoesNotContain("UiDispatch.BeginInvoke", history);
    }

    [Fact]
    public void EventBusPumpHasNoBlockingUiMarshal()
    {
        var bus = Source("Capture", "EventBus.cs");
        Assert.DoesNotContain("UiDispatch", bus);
        Assert.Contains("await _bulkQueue.Reader.WaitToReadAsync()", bus);
    }
}
