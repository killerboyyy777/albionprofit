using System.Reflection;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Capture.PhotonPackageParser;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 2 regression. Trade and loot packets are decoded under the character that
/// owned them; the bounded EventBus can delay the handlers until after a character
/// switch, so the decode stamp must survive and the switch must never be droppable.
/// The bus below is controlled explicitly (no sleeps, no timing races) so the ordering
/// "decode under Alice -> switch to Bob -> handler runs" is guaranteed by construction.
/// </summary>
public sealed class SoakStampingTests
{
    private static readonly MethodInfo OnResponseMethod =
        typeof(PhotonParser).GetMethod("OnResponse", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo OnEventMethod =
        typeof(PhotonParser).GetMethod("OnEvent", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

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

    [Fact]
    public async Task BackloggedTradesKeepDecodeStampWhenSwitchRunsFirst()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-soak-trades-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var journalService = new JournalService(journal);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            await using var events = new EventStore(Path.Combine(root, "events.db"));

            var bus = new ControlledBus();
            var handler = new TradeEventHandler(events, journalService, tracker);
            bus.Subscribe<TradeEvent>(trade => handler.HandleAsync(trade));
            var lootHandler = new LootEventHandler(events, journalService, tracker, _ => Task.FromResult(100d));
            bus.Subscribe<LootEvent>(loot => lootHandler.HandleAsync(loot));

            // The capture-thread snapshot is captured when each packet is decoded.
            var snapshot = ("Alice", "s1");
            const byte lootCode = 7;
            var receiver = new CaptureReceiver(bus, () => snapshot.Item1, () => "europe", () => snapshot)
            {
                MailReadOperationCode = 51,
                LootEventCode = lootCode
            };

            const int backlog = 12;
            for (var index = 0; index < backlog; index++)
                Respond(receiver, 51, new Dictionary<byte, object>
                {
                    [0] = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    [1] = "1|T4_CLOTH|1000|200"
                });
            Raise(receiver, lootCode, new Dictionary<byte, object>
            {
                [1] = "Rat", [2] = "Alice", [4] = "T4_CLOTH", [5] = 1L
            });
            Assert.Equal(backlog + 1, bus.QueuedCount);

            // The switch is applied behind the backlog: every handler will now see Bob.
            snapshot = ("Bob", "s2");
            await tracker.DetectedChangeAsync("Bob");
            Assert.Equal("Bob", tracker.CurrentCharacter);
            Assert.NotEqual("s1", tracker.CurrentSessionId);

            await bus.DrainAsync();

            var stored = await events.QueryTradesAsync(limit: 0);
            Assert.Equal(backlog, stored.Count);
            Assert.All(stored, trade =>
            {
                Assert.Equal("Alice", trade.Character);
                Assert.Equal("s1", trade.SessionId);
            });
            var entries = await journalService.QueryAsync(new JournalFilter(Kind: "trade"));
            Assert.Equal(backlog, entries.Count);
            Assert.All(entries, entry =>
            {
                Assert.Equal("Alice", entry.CharacterId);
                Assert.Equal("s1", entry.SessionId);
            });
            var looted = Assert.Single(await events.QueryLootsAsync(limit: 0));
            Assert.Equal("Alice", looted.Character);
            Assert.Equal("s1", looted.SessionId);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task DecodeStampedLootIsNotOverwrittenByHandlerTrackingBob()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-soak-loot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var journalService = new JournalService(journal);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.DetectedChangeAsync("Bob"); // tracker now points at Bob
            await using var events = new EventStore(Path.Combine(root, "events.db"));
            var handler = new LootEventHandler(events, journalService, tracker, _ => Task.FromResult(100d));

            // Decode stamp from Alice/s1, queued while the tracker has already moved on.
            var decoded = LootEventParser.Parse(new Dictionary<byte, object>
            {
                [1] = "Rat", [2] = "Alice", [4] = "T4_CLOTH", [5] = 2
            }, "Alice", "s1", Now)!;
            // Mark it the way CaptureReceiver does when it parses a real packet.
            EventStampGuard.MarkDecoded(decoded);
            var stored = await handler.HandleAsync(decoded, Now);

            Assert.NotNull(stored);
            Assert.Equal("Alice", stored!.Character);
            Assert.Equal("s1", stored.SessionId);
            var loots = await events.QueryLootsAsync(limit: 0);
            var loot = Assert.Single(loots);
            Assert.Equal("Alice", loot.Character);
            Assert.Equal("s1", loot.SessionId);
            var entry = Assert.Single(await journalService.QueryAsync(new JournalFilter(Kind: "loot")));
            Assert.Equal("Alice", entry.CharacterId);
            Assert.Equal("s1", entry.SessionId);

            // A hand-built, unstamped event still falls back to the tracker's identity.
            var manual = LootEventParser.Parse(new Dictionary<byte, object>
            {
                [1] = "Rat", [2] = "Alice", [4] = "T4_WOOD", [5] = 1
            }, "stale", "", Now)!;
            var stamped = await handler.HandleAsync(manual, Now);
            Assert.NotNull(stamped);
            Assert.Equal("Bob", stamped!.Character);
            Assert.Equal(tracker.CurrentSessionId, stamped.SessionId);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CharacterSwitchIsAppliedEvenWhenTheBusIsSaturated()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-soak-switch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var journalService = new JournalService(journal);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            await using var events = new EventStore(Path.Combine(root, "events.db"));

            // Capacity one: four publications, three refused. Saturation is constructed,
            // not observed by waiting on real-time timing.
            var bus = new ControlledBus(capacity: 1);
            var handler = new TradeEventHandler(events, journalService, tracker);
            bus.Subscribe<TradeEvent>(trade => handler.HandleAsync(trade));
            for (var index = 0; index < 4; index++)
            {
                var published = new TradeEvent("Alice", "s1", Now, "mail", "T4_CLOTH", 1, 100, 0);
                EventStampGuard.MarkDecoded(published);
                await bus.PublishAsync(published);
            }
            Assert.True(bus.DroppedCount > 0, "the bus must actually be saturated for this test");

            // The authoritative switch travels through the direct CharacterChanged event,
            // which bypasses the saturated queue entirely. The TCS signals completion of
            // the fire-and-forget DetectedChange call without relying on a sleep.
            var receiver = new CaptureReceiver(bus);
            receiver.CharacterChanged += (_, e) => tracker.DetectedChange(e.CharacterName);
            var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.CharacterSwitched += (_, _) => switched.TrySetResult();
            Raise(receiver, CaptureReceiver.NewCharacterEventCode, new Dictionary<byte, object> { [1] = "Bob" });
            await switched.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("Bob", tracker.CurrentCharacter);
            Assert.NotEqual("s1", tracker.CurrentSessionId);
            Assert.Equal("Bob", (await profiles.LoadStateAsync()).Active?.Name);

            // The one accepted, decode-stamped trade still belongs to Alice/s1.
            await bus.DrainAsync();
            var stored = await events.QueryTradesAsync(limit: 0);
            var trade = Assert.Single(stored);
            Assert.Equal("Alice", trade.Character);
            Assert.Equal("s1", trade.SessionId);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void AppServicesWiresOneAuthoritativeNonDroppingSwitchPath()
    {
        var services = File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App", "Services", "AppServices.cs"));

        // The direct event is the single switch path, and its faults are observed.
        Assert.Contains("CaptureReceiver.CharacterChanged += async (_, e) =>", services);
        Assert.Contains("Sessions.DetectedChangeAsync(e.CharacterName)", services);
        Assert.Contains("CaptureLog.WriteError(typeof(AppServices), exception)", services);
        // The bus-published CharacterDetectedEvent must not switch a second time.
        Assert.DoesNotContain("CaptureBus.Subscribe<CharacterDetectedEvent>", services);
        // Decode-time stamping reads both values from one immutable snapshot.
        Assert.Contains("() => Sessions.CurrentIdentity", services);
    }

    [Fact]
    public void SwitchFaultsAndGateTimeoutAreLogged()
    {
        var tracker = File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App", "Profile",
            "CharacterSessionTracker.cs"));
        Assert.Contains("Character switch to '{name}' timed out waiting for a previous switch", tracker);
        Assert.Contains("CaptureLog.WriteWarn(typeof(CharacterSessionTracker)", tracker);

        var services = File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App", "Services",
            "AppServices.cs"));
        Assert.Contains("await Sessions.DetectedChangeAsync(e.CharacterName).ConfigureAwait(false)", services);
        Assert.Contains("catch (Exception exception) { CaptureLog.WriteError(typeof(AppServices), exception); }", services);
    }

    // Finding 3: the public DetectedChange void path is fire-and-forget, so it must not
    // discard switch faults. An async void exception cannot be awaited in a test, so the
    // guarantee is asserted at the source: the same logged try/catch as the direct path.
    [Fact]
    public void DetectedChangeVoidPathLogsSwitchFaults()
    {
        var tracker = File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App", "Profile",
            "CharacterSessionTracker.cs"));
        Assert.Contains("public async void DetectedChange(string name)", tracker);
        Assert.Contains("try { await DetectedChangeAsync(name).ConfigureAwait(false); }", tracker);
        Assert.Contains("catch (Exception exception) { CaptureLog.WriteError(typeof(CharacterSessionTracker), exception); }", tracker);
        Assert.DoesNotContain("public void DetectedChange(string name) => _ = DetectedChangeAsync(name);", tracker);
    }

    // The character and session now live in one immutable record swapped with a single
    // assignment. A decode reader must never observe a new character with the old session.
    // This test proves the REAL path never produces a torn pair. Its positive control is
    // DeliberateTornIdentityWriteIsDetectedByTheObserver, which routes the same switch
    // through the IdentityWriteProbe seam and proves the detector below is not vacuous:
    // a deliberately staged (new character, old session) pair IS flagged. Determinism in
    // this test comes from two handshakes, neither a sleep nor scheduler luck:
    //   1. a ManualResetEventSlim guarantees the reader performed its first read before
    //      any switch starts, so the reader is genuinely concurrent and observed is non-empty;
    //   2. an internal seam fires on the switching thread immediately after the single
    //      identity assignment, so a read there observes every swap at the exact instant
    //      it commits. The remaining many-read loop then explores the live interleavings.
    [Fact]
    public async Task ConcurrentSwitchAndStampNeverSeeAMixedIdentity()
    {
        await using var profiles = new ProfileStore(":memory:");
        await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
        await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
        var state = await profiles.LoadStateAsync();
        var viewModel = new ProfileViewModel(profiles, state);
        await using var journal = new JournalStore(":memory:");
        using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
        await tracker.StartWithCharacterAsync("Alice");

        // Every identity the tracker can legitimately expose. One record is swapped per
        // switch, so (character, session) must always come from the same record.
        var valid = new System.Collections.Concurrent.ConcurrentBag<(string, string)>();
        valid.Add(tracker.CurrentIdentity);
        tracker.CharacterSwitched += (_, _) => valid.Add(tracker.CurrentIdentity);

        var observed = new System.Collections.Concurrent.ConcurrentBag<(string, string)>();

        // The seam runs synchronously on the switching thread right after the identity
        // assignment. Reading here makes the swap observable at a deterministically known
        // point, and recording the committed pair into valid closes the window where a
        // reader could otherwise see the new identity before CharacterSwitched fires.
        tracker.IdentitySwapped = (character, session) =>
        {
            valid.Add((character, session));
            var pair = tracker.CurrentIdentity;
            observed.Add(pair);
            Assert.Equal(character, pair.Character);
            Assert.Equal(session, pair.SessionId);
        };

        var readerStarted = new ManualResetEventSlim(false);
        var stop = false;
        var reader = System.Threading.Tasks.Task.Run(() =>
        {
            // The first read happens before the signal, so Wait() returning guarantees
            // observed.Count > 0 rather than leaving it to how the scheduler ran us.
            observed.Add(tracker.CurrentIdentity);
            readerStarted.Set();
            while (!Volatile.Read(ref stop))
                for (var index = 0; index < 500; index++) observed.Add(tracker.CurrentIdentity);
        });

        // No switch begins until the reader has definitely performed a read. The timeout
        // is only a deadlock guard; correctness does not depend on elapsed time.
        Assert.True(readerStarted.Wait(TimeSpan.FromSeconds(5)), "reader never performed its first read");
        Assert.True(observed.Count > 0, "reader must have produced a read before any switch");

        for (var index = 0; index < 200; index++)
            await tracker.DetectedChangeAsync(index % 2 == 0 ? "Bob" : "Alice");
        Volatile.Write(ref stop, true);
        await reader;

        Assert.True(observed.Count > 0);
        var known = valid.ToArray();
        Assert.NotEmpty(known);
        Assert.All(observed, pair =>
            Assert.Contains(pair, known));
        // No observed pair may pair a character with another character's session. Tracker
        // sessions are generated as "<character>|...", so a prefix mismatch is a torn pair
        // of exactly the shape the former two-field implementation exposed between writes.
        Assert.All(observed, pair =>
            Assert.False(IsTorn(pair)));
    }

    // Positive control for ConcurrentSwitchAndStampNeverSeeAMixedIdentity. Without this,
    // that test's "fails against the old two-write code" claim was unfalsifiable: the old
    // IdentitySwapped seam fired AFTER the assignment, so a torn pair could never be seen
    // there. Here the switch runs through the REAL DetectedChangeAsync path but the commit
    // is routed through the test-only IdentityWriteProbe, which recreates the legacy two
    // writes: write the new character while the old session is still live, read the torn
    // pair, then write the new session. No sleeps, one deterministic switch.
    [Fact]
    public async Task DeliberateTornIdentityWriteIsDetectedByTheObserver()
    {
        await using var profiles = new ProfileStore(":memory:");
        await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
        await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
        var state = await profiles.LoadStateAsync();
        var viewModel = new ProfileViewModel(profiles, state);
        await using var journal = new JournalStore(":memory:");
        using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
        await tracker.StartWithCharacterAsync("Alice");

        var baseline = tracker.CurrentIdentity;
        Assert.False(IsTorn(baseline), "the pre-switch identity must be consistent");

        var stagedTorn = new List<(string, string)>();
        tracker.IdentityWriteProbe = (character, session) =>
        {
            // First of the two legacy writes: new character, old session still live.
            tracker.WriteIdentityForTest(character, baseline.SessionId);
            stagedTorn.Add(tracker.CurrentIdentity);
            // Second legacy write: restore consistency before the tracker's single
            // assignment commits the authoritative pair immediately afterwards.
            tracker.WriteIdentityForTest(character, session);
        };

        await tracker.DetectedChangeAsync("Bob");

        var staged = Assert.Single(stagedTorn);
        Assert.Equal("Bob", staged.Item1);
        Assert.Equal(baseline.SessionId, staged.Item2);
        Assert.True(IsTorn(staged), "the observer must flag a deliberately staged torn pair");

        // The real single-assignment commit leaves no torn state behind.
        var committed = tracker.CurrentIdentity;
        Assert.False(IsTorn(committed), "the production single-assignment path must not leave a torn pair");
        Assert.Equal("Bob", committed.Character);
    }

    /// <summary>A torn pair is a character carrying another character's session id. Tracker
    /// sessions are generated as "&lt;character&gt;|...", so a prefix mismatch identifies it.</summary>
    private static bool IsTorn((string Character, string SessionId) pair) =>
        pair.Character.Length > 0 && pair.SessionId.Length > 0 &&
        !pair.SessionId.StartsWith(pair.Character + "|", StringComparison.Ordinal);

    private static void Respond(CaptureReceiver receiver, byte code, Dictionary<byte, object> parameters) =>
        OnResponseMethod.Invoke(receiver, new object[] { code, (short)0, "", parameters });

    private static void Raise(CaptureReceiver receiver, byte code, Dictionary<byte, object> parameters) =>
        OnEventMethod.Invoke(receiver, new object[] { code, parameters });

    /// <summary>
    /// Queues handler work for explicit draining and can refuse deliveries when full.
    /// PublishAsync completes synchronously so the order of decode, switch and drain is
    /// fully determined by the test body.
    /// </summary>
    private sealed class ControlledBus : IEventBus
    {
        private readonly int _capacity;
        private readonly Dictionary<Type, List<Func<object, Task>>> _handlers = new();
        private readonly List<Func<Task>> _queue = new();
        private readonly object _gate = new();

        public ControlledBus(int capacity = int.MaxValue) => _capacity = capacity;

        public long DroppedCount { get; private set; }

        public int QueuedCount
        {
            get { lock (_gate) return _queue.Count; }
        }

        public void Subscribe<T>(Action<T> handler) =>
            Subscribe<T>(domainEvent =>
            {
                handler(domainEvent);
                return Task.CompletedTask;
            });

        public void Subscribe<T>(Func<T, Task> handler)
        {
            lock (_gate)
            {
                if (!_handlers.TryGetValue(typeof(T), out var list))
                    _handlers[typeof(T)] = list = [];
                list.Add(domainEvent => handler((T)domainEvent));
            }
        }

        public Task PublishAsync<T>(T domainEvent, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (!_handlers.TryGetValue(typeof(T), out var handlers)) return Task.CompletedTask;
                foreach (var handler in handlers)
                {
                    if (_queue.Count >= _capacity)
                    {
                        DroppedCount++;
                        continue;
                    }
                    var captured = handler;
                    _queue.Add(() => captured(domainEvent!));
                }
            }
            return Task.CompletedTask;
        }

        public async Task DrainAsync()
        {
            while (true)
            {
                Func<Task> work;
                lock (_gate)
                {
                    if (_queue.Count == 0) return;
                    work = _queue[0];
                    _queue.RemoveAt(0);
                }
                await work().ConfigureAwait(false);
            }
        }
    }
}
