using System.Collections.ObjectModel;
using AlbionProfit.App;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Wave 4 core fixes: shutdown ordering, single-instance/stale sessions, retention
/// cancellation, checkpoint results, server-pinned refreshes and profile snapshots.
/// Service-locator wiring is checked against source where a WPF singleton is required.
/// </summary>
public sealed class Wave4CoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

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

    private static string Body(string source, string signature, int length)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start > 0, $"missing {signature}");
        return source.Substring(start, Math.Min(length, source.Length - start));
    }

    private static string TempDir(string tag)
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave4-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    public void OnExitDrainsCaptureBusBeforeClosingSessionAndFlushing()
    {
        var source = Source("App.xaml.cs");
        // Cleanup moved out of OnExit so it never blocks the dispatcher; the
        // ordering invariant now lives in ExitAsync.
        var onExit = Body(source, "private async Task ExitAsync", 2600);

        var dispose = onExit.IndexOf("bus.DisposeAsync()", StringComparison.Ordinal);
        var close = onExit.IndexOf("CloseActiveSessionAsync()", StringComparison.Ordinal);
        var flush = onExit.IndexOf("FlushAsync()", StringComparison.Ordinal);
        var stop = onExit.IndexOf("Capture?.Stop()", StringComparison.Ordinal);

        Assert.True(stop > 0, "capture must stop before the bus is drained");
        Assert.True(dispose > 0, "OnExit must drain/dispose the capture bus");
        Assert.True(close > dispose, "bus drain must precede the session close");
        Assert.True(flush > close, "session close must precede the checkpoint");
        Assert.Contains("WaitAsync(TimeSpan.FromSeconds(3))", onExit);
        Assert.Contains("catch (TimeoutException)", onExit);
        // The drain needs the concrete bus; IEventBus exposes no DisposeAsync.
        Assert.Contains("public static EventBus CaptureBus", Source("Services", "AppServices.cs"));
    }

    [Fact]
    public void GameStopDoesNotCloseJournalSession()
    {
        var source = Source("Services", "AppServices.cs");
        var gameStop = Body(source, "private static async Task OnGameStoppedAsync", 1200);
        Assert.DoesNotContain("CloseActiveSession", gameStop);
        Assert.Contains("Capture.Stop()", gameStop);
        Assert.Contains("FlushAsync()", gameStop);
    }

    [Fact]
    public void SingleInstanceMutexIsClaimedBeforeAnyStoreIsOpened()
    {
        var source = Source("App.xaml.cs");
        var mutex = source.IndexOf("new Mutex(", StringComparison.Ordinal);
        var init = source.IndexOf("AppServices.InitializeAsync()", StringComparison.Ordinal);
        Assert.True(mutex > 0 && init > mutex, "the single-instance guard must run before startup initialization");
        Assert.Contains("if (!createdNew)", source);
        Assert.Contains("Shutdown(0)", source);
    }

    [Fact]
    public void CloseActiveSessionTakesTheSameGateAsASwitch()
    {
        var source = Source("Profile", "CharacterSessionTracker.cs");
        var close = Body(source, "public async Task CloseActiveSessionAsync", 1200);
        Assert.Contains("_switchGate.WaitAsync(TimeSpan.FromSeconds(2)", close);
        Assert.Contains("finally", close);
        Assert.Contains("_switchGate.Release()", close);
    }

    [Fact]
    public async Task Item17MembersArePresentAndRaised()
    {
        var source = Source("Profile", "CharacterSessionTracker.cs");
        Assert.Contains("public event EventHandler? CharacterUpdated;", source);
        Assert.Contains("public void NotifyCharacterUpdated()", source);

        var root = TempDir("char-updated");
        try
        {
            await using var journalStore = new JournalStore(":memory:");
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            var state = new ProfileState(new AccountSettings(), new ObservableCollection<CharacterProfile>(), null);
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journalStore, () => { });
            var raised = 0;
            tracker.CharacterUpdated += (_, _) => raised++;
            tracker.NotifyCharacterUpdated();
            Assert.Equal(1, raised);
            tracker.NotifyCharacterUpdated();
            Assert.Equal(2, raised);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ProfileSaveNotifiesCharacterUpdatedAfterPersisting()
    {
        var source = Source("Profile", "ProfileViewModel.cs");
        var save = Body(source, "private async Task SaveAsync", 4000);
        var persist = save.IndexOf("SaveCharacterAsync(snapshot)", StringComparison.Ordinal);
        var notify = save.IndexOf("NotifyCharacterUpdated()", StringComparison.Ordinal);
        Assert.True(persist > 0 && notify > persist, "the notification must follow a successful save");
    }

    [Fact]
    public async Task AllCharacterStaleCloseClosesEveryOpenCharacterSession()
    {
        var root = TempDir("stale-sessions");
        try
        {
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var old = Now.AddDays(-2);
            await journal.StartSessionAsync("Alice", "alice-old", old);
            await journal.StartSessionAsync("Bob", "bob-old", old);
            await journal.StartSessionAsync("Carol", "carol-live", Now.AddMinutes(-1));

            // The overload without a character is the one startup uses. Carol started
            // inside the cutoff window and must stay open; Alice and Bob are stale.
            await journal.CloseStaleOpenSessionsAsync(Now.AddHours(-1));

            Assert.Null(await journal.GetOpenSessionAsync("Alice"));
            Assert.Null(await journal.GetOpenSessionAsync("Bob"));
            Assert.Equal("carol-live", await journal.GetOpenSessionAsync("Carol"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CheckpointReadsResultAndPreservesData()
    {
        var root = TempDir("checkpoint");
        var path = Path.Combine(root, "checkpoint.db");
        try
        {
            var db = new SqliteDatabase(path, SqlitePragmaMode.WalNormal);
            await db.Gate.WaitAsync();
            try
            {
                using var command = db.CreateCommand();
                command.CommandText = "CREATE TABLE t(v INTEGER); INSERT INTO t(v) VALUES (42);";
                command.ExecuteNonQuery();
            }
            finally
            {
                db.Gate.Release();
            }
            db.Checkpoint();
            await db.DisposeAsync();
            SqliteCheckpoint.Flush(path);

            await using var verify = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            await verify.OpenAsync();
            await using var read = verify.CreateCommand();
            read.CommandText = "SELECT v FROM t";
            Assert.Equal(42L, (long)(await read.ExecuteScalarAsync())!);
        }
        finally
        {
            Directory.Delete(root, true);
        }

        var store = Source("SqliteDatabase.cs");
        var checkpoint = Body(store, "internal static void CheckpointFile", 1400);
        Assert.Contains("ExecuteReader()", checkpoint);
        Assert.Contains("reader.GetInt64(0)", checkpoint);
        Assert.Contains("CaptureLog.WriteWarn", checkpoint);
        Assert.Contains("CheckpointFile", Source("Services", "SqliteCheckpoint.cs"));
    }

    [Fact]
    public void RetentionStopCancelsAndBoundsTheWait()
    {
        var stop = Body(Source("Services", "RetentionService.cs"), "public void Stop()", 1200);
        Assert.Contains("_cts?.Cancel()", stop);
        Assert.Contains("WaitAsync(TimeSpan.FromSeconds(3))", stop);
        Assert.Contains("_timer?.Dispose()", stop);
    }

    [Fact]
    public void RefreshPinsServerForEveryClientAndStoreCall()
    {
        var snapshots = Source("Data", "SnapshotService.cs");
        Assert.Equal(5, Count(snapshots, "server ??= _options.Server;"));
        Assert.Contains("var server = _options.Server;", snapshots);
        Assert.Contains("_client.GetPricesAsync(needed, query, cancellationToken, server)", snapshots);
        Assert.Contains("_client.GetHistoryDataAsync(itemIds, query, cancellationToken, server)", snapshots);
        Assert.Contains("GetFreshKeysAsync(server,", snapshots);
        Assert.Contains("UpsertRestQuotesAsync(quotes,", snapshots);
        Assert.Contains("SetNormalsAsync(server,", snapshots);
        Assert.Contains("CoalescingKey(itemIds, resolvedQuery, server)", snapshots);

        var client = Source("Data", "AodpClient.cs");
        Assert.Contains("var baseUrl = ResolveBaseUrl(server);", client);
        Assert.Contains("BatchIds(itemIds, endpoint, queryString, baseUrl)", client);
        Assert.Contains("FetchBatchAsync<T>(batch, endpoint, queryString, ttl, baseUrl, cancellationToken)", client);
        Assert.Contains("BuildUrl(endpoint, batch, queryString, baseUrl)", client);
    }

    [Fact]
    public async Task PinnedServerSelectsTheRequestHost()
    {
        await using var store = new MarketStore(":memory:");
        var time = new FakeTimeSource();
        var handler = new StubHttpHandler(StubHttpHandler.Json("[]"));
        var client = new AodpClient(new HttpClient(handler), store, new AodpRateLimiter(time), time);

        await client.GetPricesAsync(["T4_CLOTH"], new AodpQuery(), default, "americas");

        Assert.Contains("https://americas.albion-online-data.com/", Assert.Single(handler.Requests).Url);
    }

    [Fact]
    public async Task WalletJournalEntriesAreBalanceFactsWithZeroRealizedProfit()
    {
        var root = TempDir("wallet-deltas");
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice", WalletSilver = 100 });
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            var handler = new WalletHandler(profiles, state, new JournalService(journal), tracker);

            // 100 -> 150 -> 200: these are balance facts, not realised trades. The
            // character balance must advance once per event (never +150 from reading a
            // stale, unmutated balance twice), and neither journal entry may book P&L.
            await handler.HandleAsync(new WalletChangedEvent("Alice", 150, Now));
            await handler.HandleAsync(new WalletChangedEvent("Alice", 200, Now.AddSeconds(1)));

            Assert.Equal(200, state.Characters.Single(c => c.Name == "Alice").WalletSilver);
            Assert.Equal(200, (await profiles.LoadStateAsync()).Active!.WalletSilver);
            var entries = await journal.QueryDetailedAsync(kind: "Wallet");
            Assert.Equal(2, entries.Count);
            Assert.All(entries, entry =>
            {
                Assert.Equal(0, entry.RealizedSilver);
                Assert.Equal(0, entry.ProjectedSilver);
            });
            Assert.Equal(0, entries.Sum(entry => entry.RealizedSilver));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ProfileSnapshotsAreDetachedAndMutationsAreSerialized()
    {
        var alice = new CharacterProfile
        {
            Name = "Alice",
            WalletSilver = 100,
            MaterialsOnHand = new Dictionary<string, long>(StringComparer.Ordinal) { ["T4_WOOD"] = 1 }
        };
        var state = new ProfileState(new AccountSettings(), new ObservableCollection<CharacterProfile> { alice }, alice);

        var snapshot = ProfileStateAccess.UpdateAndSnapshot(state, "Alice", profile =>
        {
            profile.WalletSilver = 250;
            profile.MaterialsOnHand["T4_CLOTH"] = 3;
        });
        Assert.NotNull(snapshot);
        Assert.Equal(250, alice.WalletSilver);
        Assert.Equal(250, snapshot!.WalletSilver);
        Assert.Equal(3, alice.MaterialsOnHand["T4_CLOTH"]);

        // Mutating the detached copy after the fact must not touch the live graph.
        snapshot.MaterialsOnHand["T4_CLOTH"] = 99;
        Assert.Equal(3, alice.MaterialsOnHand["T4_CLOTH"]);

        Parallel.For(0, 100, index =>
            ProfileStateAccess.UpdateAndSnapshot(state, "Alice",
                profile => profile.TierCaps[$"T{index}"] = index));
        Assert.Equal(100, alice.TierCaps.Count);
        Assert.Equal(100, ProfileStateAccess.Snapshot(alice).TierCaps.Count);
    }

    private static int Count(string text, string needle)
    {
        var count = 0;
        var at = 0;
        while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += needle.Length;
        }
        return count;
    }
}
