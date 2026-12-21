using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Data;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Wave-9 UI findings: the journal's first load, the profile doability gate, the
/// header character selector and watchlist pluralisation. Service-locator-backed view
/// models are asserted against source where a real WPF dispatcher is unavailable.
/// </summary>
[Collection("StaticAppServices")]
public sealed class Wave9UiTests
{
    /// <summary>
    /// Per-test sink that remembers <em>every</em> observed message, not just the last
    /// one. While this sink is installed globally, an unrelated class running in
    /// parallel can write to it at any time; remembering only LastError let such a
    /// write erase a JournalViewModel error between the write and the test's poll
    /// (the source of the old flake). Assertions now query the recorded history so a
    /// later, unrelated error cannot make an earlier one disappear.
    /// </summary>
    private sealed class TestErrorSink : ICaptureErrorSink
    {
        private readonly object _gate = new();
        private readonly List<string> _messages = new();
        private readonly TaskCompletionSource _journalError =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<string>? _onJournalError;
        private int _journalHookFired;
        private string? _lastError;

        /// <summary>
        /// Optional hook invoked synchronously on the writer's thread exactly once, on
        /// the first JournalViewModel error. Lets the retry test snapshot the failure
        /// state (ShowEmptyState / Rows) and swap in the healthy service at a precise
        /// point - before the bounded retry's delay elapses - so neither the assertions
        /// nor the service swap race the retry. Later errors only complete the signal.
        /// </summary>
        public TestErrorSink(Action<string>? onJournalError = null) => _onJournalError = onJournalError;

        public string? LastError { get { lock (_gate) return _lastError; } }

        /// <summary>Completes once any JournalViewModel error has been recorded.</summary>
        public Task JournalErrorObserved => _journalError.Task;

        public void SetLastError(string? message)
        {
            lock (_gate)
            {
                _lastError = message;
                if (message is not null) _messages.Add(message);
            }

            if (message?.StartsWith("JournalViewModel:", StringComparison.Ordinal) == true)
            {
                if (Interlocked.Exchange(ref _journalHookFired, 1) == 0) _onJournalError?.Invoke(message);
                _journalError.TrySetResult();
            }
        }

        /// <summary>True when at least one message came from <paramref name="source"/>.</summary>
        public bool HasErrorFrom(string source) =>
            SawMessage(message => message.StartsWith(source + ":", StringComparison.Ordinal));

        /// <summary>True when any remembered message matches <paramref name="predicate"/>.</summary>
        public bool SawMessage(Func<string, bool> predicate)
        {
            lock (_gate) return _messages.Any(predicate);
        }
    }

    private static void SetService(string name, object? value) =>
        typeof(AppServices).GetProperty(name)!.GetSetMethod(true)!.Invoke(null, [value]);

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

    private static string Read(string relativePath) => File.ReadAllText(Path.Combine(RepoRoot, relativePath));

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 400 && !condition(); attempt++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    /// <summary>
    /// The test host has no WPF dispatcher, so UiDispatch.Invoke runs inline on the
    /// thread-pool continuation. Build the VM without the constructor's dispatcher-bound
    /// CollectionView and attach a view over a separate list; ResetWith then cannot be
    /// observed from the wrong thread.
    /// </summary>
    private static JournalViewModel NewHeadlessJournalViewModel()
    {
        var vm = (JournalViewModel)RuntimeHelpers.GetUninitializedObject(typeof(JournalViewModel));
        void Set(string field, object? value) => vm.GetType()
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .SetValue(vm, value);
        Set("<Rows>k__BackingField", new ResettableCollection<JournalDetail>());
        Set("<RowsView>k__BackingField", CollectionViewSource.GetDefaultView(new List<JournalDetail>()));
        Set("_period", JournalPeriod.All);
        Set("_character", "All characters");
        Set("_status", "Journal entries across characters and periods.");
        Set("_visiblePages", 1);
        Set("_summary", new JournalSummary(0, 0, 0, "", 0));
        return vm;
    }

    // ---- Finding 8: the first journal load is retried, logged and never claims "no entries" early ----

    [Fact]
    public async Task InitialLoadRetriesTransientFailureAndShowsStoredRows()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave9-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new JournalStore(":memory:");
            var ready = new JournalService(store);
            await ready.AddAsync(new JournalEntryInput(
                "trade", DateTimeOffset.UtcNow, "Alice", "s1", "T4_CLOTH", 1, 42, 40, "stored"));

            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice", WalletSilver = 100 });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileVm, ready, () => { });
            await tracker.StartWithCharacterAsync("Alice");

            // A disposed store makes the first read fail, as an opening store can on a fresh launch.
            var brokenStore = new JournalStore(":memory:");
            await brokenStore.DisposeAsync();
            var failing = new JournalService(brokenStore);

            var previousState = AppServices.ProfileState;
            var previousSessions = AppServices.Sessions;
            var previousJournal = AppServices.JournalService;
            var previousSink = CaptureLog.ErrorSink;

            // Build the VM before installing the sink so the hook can snapshot the failure
            // state synchronously, on the very thread that logs the first error. Asserting
            // there - before the bounded retry's delay elapses - removes the window where
            // a retry could repopulate Rows after a TCS woke the test thread.
            var vm = NewHeadlessJournalViewModel();
            var failureCaptured = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var capturedOnce = 0;
            var sink = new TestErrorSink(message =>
            {
                if (Interlocked.Exchange(ref capturedOnce, 1) != 0) return;
                try
                {
                    Assert.StartsWith("JournalViewModel:", message, StringComparison.Ordinal);
                    Assert.False(vm.ShowEmptyState); // failure must not show the "no entries" invitation
                    Assert.Empty(vm.Rows);
                }
                finally
                {
                    // Swap in the healthy service so the bounded retry reads the stored row.
                    SetService(nameof(AppServices.JournalService), ready);
                    failureCaptured.TrySetResult(); // completes even if an assertion threw
                }
            });

            CaptureLog.ErrorSink = sink;
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), tracker);
            SetService(nameof(AppServices.JournalService), failing);
            try
            {
                var load = vm.ActivateInitialLoadAsync();

                await failureCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(sink.HasErrorFrom("JournalViewModel"));

                // The retry must pick up the stored row from the now-ready service.
                await load.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(vm.IsInitialLoadPending);
                Assert.Single(vm.Rows);
                Assert.Equal(1, vm.Summary.Count);
                Assert.False(vm.ShowEmptyState);
                Assert.Contains("1 entries", vm.Status);
                Assert.False(vm.StatusIsError);
            }
            finally
            {
                SetService(nameof(AppServices.ProfileState), previousState);
                SetService(nameof(AppServices.Sessions), previousSessions);
                SetService(nameof(AppServices.JournalService), previousJournal);
                CaptureLog.ErrorSink = previousSink;
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task InitialLoadFailureIsLoggedAndSurfacedInsteadOfClaimingNoEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave9-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new JournalStore(":memory:");
            var ready = new JournalService(store);
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice", WalletSilver = 100 });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileVm, ready, () => { });
            await tracker.StartWithCharacterAsync("Alice");

            var brokenStore = new JournalStore(":memory:");
            await brokenStore.DisposeAsync();
            var failing = new JournalService(brokenStore);

            var previousState = AppServices.ProfileState;
            var previousSessions = AppServices.Sessions;
            var previousJournal = AppServices.JournalService;
            var sink = new TestErrorSink();
            var previousSink = CaptureLog.ErrorSink;
            CaptureLog.ErrorSink = sink;
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), tracker);
            SetService(nameof(AppServices.JournalService), failing);
            try
            {
                var vm = NewHeadlessJournalViewModel();
                await vm.ActivateInitialLoadAsync().WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(vm.IsInitialLoadPending);
                // CaptureLog.WriteError used our sink; assert the remembered history so
                // a parallel error written later cannot erase the observation.
                Assert.True(sink.HasErrorFrom("JournalViewModel"));
                Assert.True(vm.StatusIsError);
                Assert.Contains("Could not load journal entries", vm.Status);
                Assert.Contains("Refresh", vm.Status);
                Assert.False(vm.ShowEmptyState);
                Assert.Empty(vm.Rows);
            }
            finally
            {
                SetService(nameof(AppServices.ProfileState), previousState);
                SetService(nameof(AppServices.Sessions), previousSessions);
                SetService(nameof(AppServices.JournalService), previousJournal);
                CaptureLog.ErrorSink = previousSink;
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task EmptyStateAppearsOnlyAfterASuccessfulLoadWithNoRows()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave9-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new JournalStore(":memory:");
            var ready = new JournalService(store);
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileVm, ready, () => { });
            await tracker.StartWithCharacterAsync("Alice");

            var previousState = AppServices.ProfileState;
            var previousSessions = AppServices.Sessions;
            var previousJournal = AppServices.JournalService;
            SetService(nameof(AppServices.ProfileState), state);
            SetService(nameof(AppServices.Sessions), tracker);
            SetService(nameof(AppServices.JournalService), ready);
            try
            {
                var vm = NewHeadlessJournalViewModel();
                Assert.False(vm.ShowEmptyState); // nothing loaded yet
                await vm.ActivateInitialLoadAsync().WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Empty(vm.Rows);
                Assert.Equal(0, vm.Summary.Count);
                Assert.True(vm.ShowEmptyState); // genuinely no rows
                Assert.Contains("0 entries", vm.Status);
                Assert.False(vm.StatusIsError);
            }
            finally
            {
                SetService(nameof(AppServices.ProfileState), previousState);
                SetService(nameof(AppServices.Sessions), previousSessions);
                SetService(nameof(AppServices.JournalService), previousJournal);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void FirstLoadWiringUsesBoundedRetriesAndLogsFailures()
    {
        var source = Read("src/AlbionProfit.App/ViewModels/JournalViewModel.cs");
        Assert.Contains("_ = ActivateInitialLoadAsync();", source);
        Assert.Contains("internal const int InitialLoadMaxAttempts = 3;", source);
        Assert.Contains("CaptureLog.WriteError(typeof(JournalViewModel), exception)", source);
        Assert.Contains("SetStatusError($\"Could not load journal entries", source);
        Assert.Contains("IsInitialLoadPending = true;", source);
        Assert.Contains("ShowEmptyState = false;", source);
        Assert.Contains("ShowEmptyState = Rows.Count == 0;", source);
    }

    // ---- Finding 9: "Only show what I can do" drives the doability filter gate ----

    [Fact]
    public async Task OnlyShowWhatICanDoOpensTheDoabilityGate()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave9-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            var character = new CharacterProfile { Name = "Alice", WalletSilver = 10 };
            var state = new ProfileState(
                new AccountSettings(), new ObservableCollection<CharacterProfile> { character }, character);
            var vm = new ProfileViewModel(profiles, state);

            var opportunity = new Opportunity("Flipper", "flip", "T4_CLOTH", "Bridgewatch",
                100, 1, 1, 0, 0, DateTimeOffset.UtcNow, 1, RequiredSilver: 500);
            var doability = new DoabilityService();

            Assert.False(vm.OnlyShowWhatICanDo);
            Assert.True(doability.Evaluate(opportunity, character, character.Filters).Allowed); // gate off

            vm.OnlyShowWhatICanDo = true;
            Assert.True(character.Filters.Master);
            Assert.True(character.Filters.Affordability);
            Assert.True(character.OnlyAffordable);
            Assert.True(vm.OnlyShowWhatICanDo);

            // Callers pass profile.Filters, so Evaluate must now block the costly flip.
            var verdict = doability.Evaluate(opportunity, character, character.Filters);
            Assert.False(verdict.Allowed);
            Assert.Contains("Not affordable", verdict.Reasons);

            vm.OnlyShowWhatICanDo = false;
            Assert.False(character.Filters.Master);
            Assert.True(doability.Evaluate(opportunity, character, character.Filters).Allowed);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ProfileCheckboxAndGateAreWiredWithoutRemovingOtherSwitches()
    {
        var xaml = Read("src/AlbionProfit.App/Views/ProfileView.xaml");
        Assert.Contains("IsChecked=\"{Binding OnlyShowWhatICanDo}\"", xaml);
        Assert.DoesNotContain("IsChecked=\"{Binding ActiveCharacter.OnlyAffordable}\"", xaml);
        foreach (var binding in new[]
        {
            "Account.Premium", "ActiveCharacter.Premium", "ActiveCharacter.Filters.Master",
            "ActiveCharacter.Filters.Affordability", "ActiveCharacter.Filters.CraftMastery",
            "ActiveCharacter.Filters.RefineMastery", "ActiveCharacter.Filters.MaterialsVsMoney",
            "ActiveCharacter.Filters.CarryWeight", "ActiveCharacter.Filters.IslandSize",
            "ActiveCharacter.Filters.LaborerSlots"
        })
            Assert.Contains($"IsChecked=\"{{Binding {binding}}}\"", xaml);

        var source = Read("src/AlbionProfit.App/Profile/ProfileViewModel.cs");
        Assert.Contains("character.Filters.Master = value;", source);
        Assert.Contains("character.OnlyAffordable = value;", source);
    }

    // ---- Finding 11: header character selector shows the character name ----

    [Fact]
    public void HeaderCharacterComboUsesAnExplicitNameTemplate()
    {
        var xaml = Read("src/AlbionProfit.App/Views/MainWindow.xaml");
        var start = xaml.IndexOf("ItemsSource=\"{Binding Characters}\"", StringComparison.Ordinal);
        Assert.True(start > 0, "header character ComboBox not found");
        var combo = xaml.Substring(start, Math.Min(600, xaml.Length - start));
        Assert.Contains("<ComboBox.ItemTemplate>", combo);
        Assert.Contains("<TextBlock Text=\"{Binding Name}\" />", combo);
        Assert.DoesNotContain("DisplayMemberPath", combo);
    }

    // ---- Finding 13: the watchlist rule count is pluralised ----

    [Fact]
    public void RuleCountUsesSingularForOneRule()
    {
        Assert.Equal("1 rule", WatchlistViewModel.RuleCount(1));
        Assert.Equal("2 rules", WatchlistViewModel.RuleCount(2));
        Assert.Equal("0 rules", WatchlistViewModel.RuleCount(0));
    }

    [Fact]
    public void WatchlistStatusUsesThePluralisedCount()
    {
        var source = Read("src/AlbionProfit.App/ViewModels/WatchlistViewModel.cs");
        Assert.Contains("$\"{RuleCount(Rules.Count)} for {character}\"", source);
        Assert.DoesNotContain("$\"{Rules.Count} rules for {character}\"", source);
    }

    // ---- 12: Houses=0 must not produce NaN in the per-house figure ----

    [Fact]
    public void LaborerWithNoHousesHasFiniteFigures()
    {
        var result = LaborerCalculator.Calculate(
            new LaborerInput("WARRIOR", 4, 500, 1, 0, 100, "Bridgewatch"),
            CraftCatalog.Empty());

        Assert.Equal(0, result.SourcedProfitPerHouse);
        Assert.Equal(0, result.TotalProfit);
        Assert.False(double.IsNaN(result.SourcedProfitPerLaborer));
        Assert.False(double.IsInfinity(result.SourcedProfitPerLaborer));
        Assert.False(double.IsNaN(result.SourcedDailyFame));
        Assert.False(double.IsNaN(result.Yield));
    }

    // ---- Follow-up: additive fee model on gross for a full-journal sale ----

    [Fact]
    public void FullJournalSaleUsesAdditiveFeesOnGross()
    {
        var data = CraftCatalog.Empty();
        typeof(CraftCatalog)
            .GetField("<JournalMin>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(data, new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["T4_JOURNAL_WARRIOR_FULL"] = 100_000d
            });

        var result = LaborerCalculator.Calculate(
            new LaborerInput("WARRIOR", 4, 500, 1, 1, 0, "Bridgewatch",
                PostJournal: true, Premium: true), data);

        // Wiki example: 100,000 - 4,000 premium tax - 2,500 setup fee = 93,500.
        Assert.True(result.PricesKnown);
        Assert.Equal(93_500d, result.FullPriceNet, 6);
        Assert.Equal(100_000d, result.FullPriceNet
            + Math.Ceiling(100_000d * LaborerModel.PremiumTaxRate)
            + Math.Ceiling(100_000d * LaborerModel.SetupFeeRate), 6);
    }

    // ---- 13: widen UnitPrice before multiplying long quantities ----

    [Fact]
    public void ActualBasisWidensBeforeMultiplyingLargeLots()
    {
        const long price = 3_000_000_000_000_000_000L; // × 4 exceeds long.MaxValue
        const long quantity = 4;
        var trades = new[]
        {
            new ActualTrade(0, DateTimeOffset.UtcNow, "Alice", "T4_CLOTH", "buy",
                quantity, price, "Bridgewatch", MarketChannel.Instant, "manual"),
            new ActualTrade(0, DateTimeOffset.UtcNow, "Alice", "T4_CLOTH", "sell",
                quantity, price, "Bridgewatch", MarketChannel.Instant, "manual")
        };

        var basis = ActualCostBasis.From(trades);

        Assert.True(basis.HasBuy);
        Assert.True(basis.HasSell);
        Assert.Equal((double)price, basis.BuyPrice!.Value);
        Assert.Equal((double)price, basis.SellPrice!.Value);
    }

    // ---- 14: profile trade rows refresh on CharacterUpdated and keep other tabs' overrides ----

    [Fact]
    public async Task ProfileTradeRowsRefreshOnCharacterUpdatedAndNeverClobberOtherTabs()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-wave9-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            var character = new CharacterProfile { Name = "Alice", City = "Martlock" };
            var state = new ProfileState(new AccountSettings(),
                new ObservableCollection<CharacterProfile> { character }, character);
            var vm = new ProfileViewModel(profiles, state);

            // Another tab saves overrides for this same character after this tab loaded.
            var externalChannels = new MarketChannelPair(MarketChannel.Order, MarketChannel.Order);
            var externalCities = new CityPair("Caerleon", "Caerleon");
            character.CalculatorChannels["Flipper"] = externalChannels;
            character.CalculatorCities["Flipper"] = externalCities;

            await using var journal = new JournalStore(":memory:");
            using var tracker = new CharacterSessionTracker(profiles, vm, journal, () => { });
            var previousSessions = AppServices.Sessions;
            SetService(nameof(AppServices.Sessions), tracker);
            vm.AttachCharacterUpdates();
            try
            {
                tracker.NotifyCharacterUpdated();
                var flipper = vm.CalculatorTrades.Single(row => row.Calculator == "Flipper");
                Assert.Equal(MarketChannel.Order, flipper.BuyChannel);
                Assert.Equal(MarketChannel.Order, flipper.SellChannel);
                Assert.Equal("Caerleon", flipper.BuyCity);
                Assert.Equal("Caerleon", flipper.SellCity);

                // A save with no edits on this tab must not write stale rows back.
                vm.ApplyTradePreferenceOverrides(character);
                Assert.Equal(externalChannels, character.CalculatorChannels["Flipper"]);
                Assert.Equal(externalCities, character.CalculatorCities["Flipper"]);
            }
            finally
            {
                SetService(nameof(AppServices.Sessions), previousSessions);
                vm.AttachCharacterUpdates();
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // ---- 15: grid and aggregates are read inside one snapshot gate ----

    [Fact]
    public void GridAndAggregatesShareOneSnapshotGate()
    {
        var cases = new (string File, string[] Queries)[]
        {
            ("LootLogViewModel.cs",
                ["QueryLootsAsync", "GetLootTotalsAsync", "QueryLootPlayerAggregatesAsync"]),
            ("TradeMonitorViewModel.cs",
                ["QueryTradesAsync", "GetTradeTotalsAsync", "QueryTradeItemAggregatesAsync",
                 "QueryTradeHourAggregatesAsync"]),
            ("StorageHistoryViewModel.cs",
                ["QueryStorageAsync", "GetStorageTotalsAsync"])
        };

        foreach (var (file, queries) in cases)
        {
            var source = Read(Path.Combine("src", "AlbionProfit.App", "ViewModels", file));
            var gate = source.IndexOf("await _snapshotGate.WaitAsync()", StringComparison.Ordinal);
            Assert.True(gate > 0, $"{file}: snapshot gate not acquired");
            var release = source.IndexOf("_snapshotGate.Release()", gate, StringComparison.Ordinal);
            Assert.True(release > gate, $"{file}: snapshot gate not released");
            var reader = source[gate..release];
            foreach (var query in queries)
                Assert.Contains(query, reader);
        }
    }

    // ---- 16: shutdown waits for the bucket rebuild instead of disposing under it ----

    [Fact]
    public async Task DisposeWaitsForBucketRebuildAndNeverDisposesUnderIt()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-wave9-{Guid.NewGuid():N}.db");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var priorHook = JournalStore.RebuildCommitHook;
        JournalStore.RebuildCommitHook = dbPath =>
        {
            if (!string.Equals(dbPath, path, StringComparison.Ordinal)) return;
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        try
        {
            var store = new JournalStore(path) { RebuildDisposeTimeout = TimeSpan.FromMilliseconds(100) };
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var rebuild = store.BucketBuildTask;
            Assert.NotNull(rebuild);
            Assert.False(rebuild!.IsCompleted);

            var dispose = store.DisposeAsync().AsTask();
            await Task.Delay(250);
            Assert.False(dispose.IsCompleted); // must not dispose while the worker owns its connection
            Assert.Equal(JournalBucketBuildState.Running, store.BucketBuildState);

            release.TrySetResult();
            await dispose.WaitAsync(TimeSpan.FromSeconds(15));
            // A worker that outlived the grace period is left alive rather than freed
            // underneath; once it stops, a further dispose completes normally.
            await store.DisposeAsync();
        }
        finally
        {
            JournalStore.RebuildCommitHook = priorHook;
            release.TrySetResult();
        }
    }

    // ---- 17: ranking signature reflects caps, doability filters and market revision ----

    [Fact]
    public void RankingSignatureIncludesCapsFiltersAndMarketRevision()
    {
        var weights = new OptimizerWeights();
        var baseline = OptimizerViewModel.RankingSignature(1, weights, "caps", "00000000", "market");

        Assert.Equal(baseline,
            OptimizerViewModel.RankingSignature(1, weights, "caps", "00000000", "market"));
        Assert.NotEqual(baseline,
            OptimizerViewModel.RankingSignature(1, weights, "caps-2", "00000000", "market"));
        Assert.NotEqual(baseline,
            OptimizerViewModel.RankingSignature(1, weights, "caps", "10000000", "market"));
        Assert.NotEqual(baseline,
            OptimizerViewModel.RankingSignature(1, weights, "caps", "00000000", "market-2"));
        Assert.NotEqual(baseline, OptimizerViewModel.RankingSignature(1, weights));

        var profile = new CharacterProfile();
        profile.TierCaps["weapons"] = 4;
        var lowered = OptimizerViewModel.ProfileCapsKey(profile);
        profile.TierCaps["weapons"] = 8;
        Assert.NotEqual(lowered, OptimizerViewModel.ProfileCapsKey(profile));

        var filters = new DoabilityFilters();
        var off = OptimizerViewModel.DoabilityFiltersKey(filters);
        Assert.Equal(8, off.Length);
        filters.Affordability = true;
        Assert.NotEqual(off, OptimizerViewModel.DoabilityFiltersKey(filters));
    }

    // ---- 18: LastError is scoped to an injected sink, not the global one ----

    [Fact]
    public void LastErrorIsScopedToTheInjectedSink()
    {
        var first = new TestErrorSink();
        var second = new TestErrorSink();
        var previous = CaptureLog.ErrorSink;
        try
        {
            CaptureLog.ErrorSink = first;
            CaptureLog.WriteError(typeof(Wave9UiTests), new InvalidOperationException("first failure"));
            Assert.True(first.SawMessage(message =>
                message.StartsWith("Wave9UiTests:", StringComparison.Ordinal)
                && message.Contains("first failure", StringComparison.Ordinal)));

            CaptureLog.ErrorSink = second;
            Assert.False(second.HasErrorFrom("Wave9UiTests")); // first's error cannot leak into a fresh sink
            CaptureLog.WriteError(typeof(Wave9UiTests), new InvalidOperationException("second failure"));
            Assert.True(second.SawMessage(message =>
                message.StartsWith("Wave9UiTests:", StringComparison.Ordinal)
                && message.Contains("second failure", StringComparison.Ordinal)));
            Assert.True(first.SawMessage(message =>
                message.StartsWith("Wave9UiTests:", StringComparison.Ordinal)
                && message.Contains("first failure", StringComparison.Ordinal)));
            Assert.False(first.SawMessage(message =>
                message.StartsWith("Wave9UiTests:", StringComparison.Ordinal)
                && message.Contains("second failure", StringComparison.Ordinal)));
        }
        finally
        {
            CaptureLog.ErrorSink = previous;
        }
    }
}
