using System.Collections.ObjectModel;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services.AodpUpload;
using AlbionProfit.App.ViewModels;
using AlbionProfit.App.Views;
using Microsoft.Data.Sqlite;

namespace AlbionProfit.App.Services;

/// <summary>Simple in-process service locator: the WPF views call these services directly.</summary>
public static class AppServices
{
    /// <summary>Raised when a server change swaps in a different AlertSettings instance.</summary>
    public static event EventHandler? AlertSettingsChanged;

    private static IReadOnlyList<string> _hotSet = [];
    private static IReadOnlyList<string> _watchlistIds = [];
    private static CancellationTokenSource? _snapshotCts;
    private static Task? _snapshotTask;
    private static CountdownWindow? _countdownWindow;

    /// <summary>Set as soon as shutdown starts so no in-flight switch can reopen a session.</summary>
    public static bool ShutdownRequested { get; private set; }

    public static void RequestShutdown() => ShutdownRequested = true;

    public static string CacheDirectory { get; private set; } = "";

    public static string StoreDirectory { get; private set; } = "";

    public static MarketStore Market { get; private set; } = null!;

    public static AodpClient Aodp { get; private set; } = null!;

    public static AodpOptions? AodpOptions { get; private set; }

    public static SnapshotService Snapshots { get; private set; } = null!;

    public static ItemCatalog Catalog { get; private set; } = null!;

    public static CraftCatalog CraftCatalog { get; private set; } = null!;

    public static ProfileStore Profiles { get; private set; } = null!;

    public static JournalStore Journal { get; private set; } = null!;

    public static JournalService JournalService { get; private set; } = null!;

    public static JournalViewModel JournalViewModel { get; private set; } = null!;

    /// <summary>
    /// One-off bucket rebuild after a schema migration / first open of an older DB.
    /// It runs on a worker; progress is available through Journal.BucketBuildState.
    /// </summary>
    public static Task? JournalBucketRebuild { get; private set; }

    public static IJournalFeed JournalFeed { get; private set; } = null!;

    public static EventStore Events { get; private set; } = null!;

    public static ActualTradeStore ActualTrades { get; private set; } = null!;

    public static TradeEventHandler TradeEvents { get; private set; } = null!;

    public static LootEventHandler LootEvents { get; private set; } = null!;

    public static HistoryStore History { get; private set; } = null!;

    public static StorageEventHandler StorageEvents { get; private set; } = null!;

    public static GatheringEventHandler GatheringEvents { get; private set; } = null!;

    public static AlertSettingsStore AlertSettingsStore { get; private set; } = null!;

    public static AlertSettings AlertSettings { get; private set; } = new();

    public static AlertCenter Alerts { get; private set; } = null!;

    public static DealScanner Scanner { get; private set; } = null!;

    public static ITimeSource Clock { get; private set; } = null!;

    public static AlertCenterViewModel AlertCenterViewModel { get; private set; } = null!;

    public static WatchlistViewModel WatchlistViewModel { get; private set; } = null!;

    public static TradeMonitorViewModel TradeMonitorViewModel { get; private set; } = null!;

    public static LootLogViewModel LootLogViewModel { get; private set; } = null!;

    public static StorageHistoryViewModel StorageHistoryViewModel { get; private set; } = null!;

    public static GatheringViewModel GatheringViewModel { get; private set; } = null!;

    public static ProfileState ProfileState { get; private set; } = null!;

    public static ProfileViewModel ProfileViewModel { get; private set; } = null!;

    public static CharacterSessionTracker Sessions { get; private set; } = null!;

    public static WatchlistStore Watchlist { get; private set; } = null!;

    public static FlipScanner Flipper { get; private set; } = null!;

    public static BlackMarketScanner BlackMarket { get; private set; } = null!;

    public static FlipperViewModel FlipperViewModel { get; private set; } = null!;

    public static BlackMarketViewModel BlackMarketViewModel { get; private set; } = null!;

    public static SniperViewModel SniperViewModel { get; private set; } = null!;

    public static SettingsViewModel SettingsViewModel { get; private set; } = null!;

    public static CraftViewModel CraftingViewModel { get; private set; } = null!;

    public static CraftViewModel RefiningViewModel { get; private set; } = null!;

    public static CookingViewModel CookingViewModel { get; private set; } = null!;

    public static EnchantingViewModel EnchantingViewModel { get; private set; } = null!;

    public static LaborersViewModel LaborersViewModel { get; private set; } = null!;

    public static IslandViewModel IslandViewModel { get; private set; } = null!;

    public static TransportViewModel TransportViewModel { get; private set; } = null!;

    public static OptimizerStore OptimizerStore { get; private set; } = null!;

    public static OpportunityCollector Collector { get; private set; } = null!;

    public static OptimizerService Optimizer { get; private set; } = null!;

    public static OptimizerViewModel OptimizerViewModel { get; private set; } = null!;

    public static DashboardViewModel DashboardViewModel { get; private set; } = null!;

    public static LifecycleSettingsStore LifecycleStore { get; private set; } = null!;

    public static CaptureSettingsStore CaptureSettingsStore { get; private set; } = null!;

    public static RetentionSettingsStore RetentionSettingsStore { get; private set; } = null!;

    public static RetentionSettings RetentionSettings { get; private set; } = new();

    public static RetentionService? Retention { get; private set; }

    /// <summary>Capture-at-launch preference; defaults to ON.</summary>
    public static CaptureSettings CaptureSettings { get; private set; } = new();

    /// <summary>Background AODP uploader; reads UploadToAodp at publish time.</summary>
    public static AodpMarketUploader? AodpUploader { get; private set; }

    private static CaptureAutoStart? _captureAutoStart;

    /// <summary>Status of the last capture auto-start attempt, for the Settings view.</summary>
    public static string LastCaptureMessage => _captureAutoStart?.Status ?? "Capture not initialized.";

    public static LifecycleSettings Lifecycle { get; private set; } = new();

    public static ILoginStartup LoginStartup { get; private set; } = null!;

    public static GameLifecycleWatcher GameWatcher { get; private set; } = null!;

    public static string LastLifecycleMessage { get; private set; } = "";

    public static FirstRunService FirstRun { get; private set; } = null!;

    public static bool IsOffline { get; private set; }

    public static string OfflineMessage { get; private set; } = "";

    private static DoabilityService? _doability;

    /// <summary>One shared evaluator; previously a new one was allocated per grid row.</summary>
    public static DoabilityService Doability => _doability ??= new DoabilityService(id =>
    {
        var item = Catalog.Items.GetValueOrDefault(id);
        return (item?.Tier ?? 0, item?.Enchantment ?? 0,
            ProfileCategories.For(item?.Category, id));
    });

    /// <summary>Profile tier/enchant caps applied to every optimizer opportunity.</summary>
    public static Func<string, bool> ItemAllowed => id =>
    {
        var item = Catalog.Items.GetValueOrDefault(id);
        var profile = ActiveCharacter;
        if (item is null || profile is null) return true;
        var category = ProfileCategories.For(item.Category, item.Id);
        return item.Tier <= profile.TierCaps.GetValueOrDefault(category, 8)
               && item.Enchantment <= profile.EnchantCaps.GetValueOrDefault(category, 3);
    };

    /// <summary>Concrete bus so shutdown can drain and dispose it with a bounded wait.</summary>
    public static EventBus CaptureBus { get; private set; } = null!;

    public static CaptureReceiver CaptureReceiver { get; private set; } = null!;

    public static CaptureHost Capture { get; private set; } = null!;

    public static FlipFilterOptions FlipFilters { get; } = new();

    public static TimeSpan TimePerFlip { get; set; } = TimeSpan.FromSeconds(90);

    public static AccountSettings Account => ProfileState.Account;

    /// <summary>Per-character premium wins; the account flag is the fallback.</summary>
    public static bool Premium => ActiveCharacter?.Premium ?? Account.Premium;

    /// <summary>
    /// Rebinds everything that captured the server at construction time. AODP options,
    /// snapshot queries and per-server alert settings all follow the account server.
    /// </summary>
    public static async Task RebindServerAsync(string? server, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(server)) return;
        var target = server.Trim();
        var changed = !string.Equals(Account.Server, target, StringComparison.Ordinal)
                      || (Snapshots is not null && !string.Equals(Snapshots.Server, target, StringComparison.Ordinal));
        if (!changed) return;

        Account.Server = target;
        if (AodpOptions is not null) AodpOptions.Server = target;
        if (Snapshots is not null) Snapshots.Server = target;
        if (AlertSettingsStore is not null)
        {
            AlertSettings = await AlertSettingsStore.LoadAsync(target, cancellationToken).ConfigureAwait(false);
            AlertSettingsChanged?.Invoke(null, EventArgs.Empty);
        }
        Capture?.UpdateIdentity(target, Sessions?.CurrentCharacter ?? "");
    }

    public static CharacterProfile? ActiveCharacter => ProfileStateAccess.Read(() =>
        Sessions?.CurrentCharacter is { Length: > 0 } name
            ? ProfileState.Characters.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
            : ProfileState.Active);

    public static IReadOnlyList<string> CurrentHotSet => _hotSet;

    /// <summary>
    /// Watchlist ids currently folded into the hot set. The collector unions these with
    /// its top-20 price cut so a watched item can never be dropped by ranking alone.
    /// </summary>
    public static IReadOnlyList<string> WatchlistHotIds => _watchlistIds;

    /// <summary>Headless seam: inject watchlist ids without a live capture or watchlist store.</summary>
    internal static void SetWatchlistHotIds(IReadOnlyList<string> ids) => _watchlistIds = ids.ToArray();

    /// <summary>Hot-set provider passed to SnapshotService; always follows the active character.</summary>
    public static Func<CancellationToken, Task<IReadOnlyList<string>>> HotSetProvider =>
        _ => Task.FromResult(_hotSet);

    public static async Task InitializeAsync(CancellationToken cancellationToken = default)
        => await InitializeAsync(AppContext.BaseDirectory, cancellationToken).ConfigureAwait(true);

    /// <summary>
    /// Base-directory seam: production passes AppContext.BaseDirectory, while a test can point
    /// startup at a temporary tree to exercise corruption recovery without touching the
    /// installed runtime folders.
    /// </summary>
    internal static async Task InitializeAsync(string baseDirectory, CancellationToken cancellationToken)
    {
        // A crash between the two restore renames leaves the store folder absent with a
        // durable recovery marker. Finish or undo that swap BEFORE any store is opened.
        BackupService.RecoverPendingSwap();

        CacheDirectory = Path.Combine(baseDirectory, "cache");
        StoreDirectory = Path.Combine(baseDirectory, "store");
        EnsurePrivateDirectory(CacheDirectory);
        EnsurePrivateDirectory(StoreDirectory);

        var marketPath = Path.Combine(CacheDirectory, "market.db");
        Market = OpenStoreWithRecovery(marketPath, "Market cache", path => new MarketStore(path),
            recreateOnCorruption: true);
        var journalPath = Path.Combine(StoreDirectory, "journal.db");
        Journal = OpenStoreWithRecovery(journalPath, "Journal", path => new JournalStore(path),
            recreateOnCorruption: false);
        JournalService = new JournalService(Journal);
        JournalFeed = new DeferredJournalFeed(JournalService);
        // Publishing the store's worker task here keeps the migration rebuild off the
        // startup/UI thread and lets callers observe progress without blocking reads.
        JournalBucketRebuild = Journal.StartBucketRebuildAsync();

        // Profile state must exist before anything reads Account (which resolves through it).
        var profilePath = Path.Combine(StoreDirectory, "profile.db");
        Profiles = OpenStoreWithRecovery(profilePath, "Profile", path => new ProfileStore(path),
            recreateOnCorruption: false);
        ProfileState = await LoadSettingsWithRecoveryAsync(profilePath, "Profile settings",
            () => Profiles.LoadStateAsync(cancellationToken),
            () => new ProfileState(new AccountSettings(), new ObservableCollection<CharacterProfile>(), null),
            cancellationToken).ConfigureAwait(true);
        var identityResolver = new GameinfoIdentityResolver(new HttpClient(), "https://gameinfo.albiononline.com/api/gameinfo");
        ProfileViewModel = new ProfileViewModel(Profiles, ProfileState, identityResolver);

        var alertsPath = Path.Combine(StoreDirectory, "alerts.db");
        AlertSettingsStore = OpenStoreWithRecovery(alertsPath, "Alert settings",
            path => new AlertSettingsStore(path), recreateOnCorruption: true);
        AlertSettings = await LoadSettingsWithRecoveryAsync(alertsPath, "Alert settings",
            () => AlertSettingsStore.LoadAsync(Account.Server, cancellationToken), () => new AlertSettings(),
            cancellationToken).ConfigureAwait(true);
        Alerts = new AlertCenter();
        var time = new SystemTimeSource();
        Clock = time;
        var aodpOptions = AodpOptions = new AodpOptions { Server = Account.Server };
        Aodp = new AodpClient(
            AodpClient.CreateHttpClient(aodpOptions),
            Market,
            new AodpRateLimiter(time, aodpOptions.RequestsPerMinute, aodpOptions.RequestsPerFiveMinutes),
            time,
            aodpOptions);

        var datasets = new DatasetRepository(new HttpClient());
        // The ~23 MB item dump is parsed on a worker, not the startup UI thread.
        // The parse runs on a worker, but the continuation must return to the UI
        // dispatcher: every ICollectionView created below is DispatcherObject-affine.
        try
        {
            Catalog = await Task.Run(() => ItemCatalog.LoadAsync(datasets, cancellationToken), cancellationToken)
                .ConfigureAwait(true);
            CraftCatalog = await Task.Run(() => CraftCatalog.LoadAsync(datasets, Catalog, cancellationToken), cancellationToken)
                .ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            // A failed first dataset download must not prevent the shell from opening.
            // The views show missing prices; cached data can be used when it arrives.
            IsOffline = true;
            OfflineMessage = $"Offline: datasets unavailable. {exception.Message}";
            Catalog ??= ItemCatalog.Empty();
            CraftCatalog ??= CraftCatalog.Empty();
        }

        Snapshots = new SnapshotService(Aodp, Market, time, new SnapshotOptions { Server = Account.Server });

        var seeds = FirstRunService.SeedItems(new DatasetOptions().DataDirectory);
        var bootstrapIds = seeds.Count > 0 ? seeds : Catalog.MarketableIds.Take(100).ToArray();
        FirstRun = new FirstRunService(Path.Combine(StoreDirectory, "first-run.flag"),
            token => Snapshots.RefreshBaselineAsync(bootstrapIds, token));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await FirstRun.BootstrapAsync(timeout.Token).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            IsOffline = true;
            OfflineMessage = $"Offline: using cached prices. {exception.Message}";
        }
        Flipper = new FlipScanner(Market, Aodp, Catalog, time);
        BlackMarket = new BlackMarketScanner(Market, Aodp, Catalog, time);
        FlipperViewModel = new FlipperViewModel();
        BlackMarketViewModel = new BlackMarketViewModel();

        Watchlist = OpenStoreWithRecovery(Path.Combine(StoreDirectory, "watchlist.db"), "Watchlist",
            path => new WatchlistStore(path), recreateOnCorruption: false);
        _watchlistIds = await Watchlist.ListAsync(cancellationToken).ConfigureAwait(true);

        Sessions = new CharacterSessionTracker(Profiles, ProfileViewModel, Journal, RefreshHotSet);
        // A crash or forced kill leaves sessions open for every character, not just the
        // one that happens to be active on this launch. The single-instance mutex in
        // App.OnStartup keeps a second copy from closing this process's live session.
        await Journal.CloseStaleOpenSessionsAsync(DateTimeOffset.UtcNow, cancellationToken)
            .ConfigureAwait(true);
        await Sessions.StartWithCharacterAsync(ActiveCharacter?.Name ?? "").ConfigureAwait(true);
        RefreshHotSet();

        Events = OpenStoreWithRecovery(Path.Combine(StoreDirectory, "events.db"), "Event history",
            path => new EventStore(path), recreateOnCorruption: false);
        ActualTrades = OpenStoreWithRecovery(Path.Combine(StoreDirectory, "actual.db"), "Actual trades",
            path => new ActualTradeStore(path), recreateOnCorruption: false);
        TradeEvents = new TradeEventHandler(Events, JournalService, Sessions, ActualTrades);
        LootEvents = new LootEventHandler(Events, JournalService, Sessions, itemId =>
            SnapshotPrices.LoadAsync(Market, Account.Server, [itemId]).ContinueWith(task =>
                (double) task.Result.GetValueOrDefault(itemId), TaskScheduler.Default));

        // Once retention has aged out all storage rows, the character's on-hand
        // materials are the authority for the next running balance.
        History = OpenStoreWithRecovery(Path.Combine(StoreDirectory, "history.db"), "Storage history",
            path => new HistoryStore(path,
                (character, itemId) => ProfileStateAccess.MaterialOnHand(ProfileState, character, itemId)),
            recreateOnCorruption: false);
        StorageEvents = new StorageEventHandler(History, Profiles, ProfileState, Sessions);
        GatheringEvents = new GatheringEventHandler(History, JournalService, Sessions, itemId =>
            SnapshotPrices.LoadAsync(Market, Account.Server, [itemId]).ContinueWith(task =>
                (double) task.Result.GetValueOrDefault(itemId), TaskScheduler.Default));
        Retention = new RetentionService(Events, History, Journal, () => RetentionSettings);

        CaptureBus = new EventBus();
        // The snapshot provider is read on the capture thread at decode time, so a
        // trade/loot packet is attributed to the character/session that actually
        // produced it, not to whichever character is active when a handler finally runs.
        CaptureReceiver = new CaptureReceiver(CaptureBus,
            () => ActiveCharacter?.Name ?? "", () => Account.Server,
            () => Sessions.CurrentIdentity);
        // Exactly ONE authoritative character-switch path: the direct, synchronous
        // CaptureReceiver.CharacterChanged event. It is raised on the capture thread
        // outside the bounded EventBus queue, so a detection cannot be dropped under
        // saturation. The bus-published CharacterDetectedEvent is deliberately NOT
        // wired to a session switch (see the subscription block below); it remains an
        // observation event carried by the dedicated non-dropping lane.
        // DetectedChangeAsync can fail (journal/profile I/O) or be skipped on a busy gate.
        // The old bus handler's faults were caught and logged by the pump; keep that guarantee
        // on the direct path instead of discarding a fire-and-forget task.
        CaptureReceiver.CharacterChanged += async (_, e) =>
        {
            // A detected character begins a new capture session: restart op-code diagnostics.
            CaptureLog.ResetOpCodeDiagnostics();
            try { await Sessions.DetectedChangeAsync(e.CharacterName).ConfigureAwait(false); }
            catch (Exception exception) { CaptureLog.WriteError(typeof(AppServices), exception); }
        };
        Capture = new CaptureHost(CaptureBus, CaptureReceiver);
        RegisterCaptureProviders(Capture, payload => CaptureReceiver.ReceivePacket(payload));
        _captureAutoStart = new CaptureAutoStart(Capture);
        Capture.StatusChanged += (_, status) =>
        {
            if (!status.IsRunning) Sessions.StopCapture();
        };
        var orderHandler = new MarketOrderHandler(Snapshots);
        // A CharacterDetectedEvent is published for observers (and for the dedicated
        // non-dropping lane), but it intentionally has no switching subscriber: the
        // direct CaptureReceiver.CharacterChanged subscription above is the only path
        // that switches sessions. Wiring both used to risk a second switch/churn and,
        // under queue saturation, the bus path could be dropped entirely.
        // Async handler overloads are awaited by the bus pump, so capture side effects
        // (journal writes) complete before the next queued event.
        CaptureBus.Subscribe<MarketOrderEvent>(domainEvent => orderHandler.HandleAsync(domainEvent));
        // AODP gets market orders only; the delegate re-reads the persisted toggle so a
        // settings change takes effect at runtime without restarting capture.
        AodpUploader = new AodpMarketUploader(new AodpIngest(options: aodpOptions),
            () => CaptureSettings.UploadToAodp);
        AodpUploader.Subscribe(CaptureBus);
        CaptureBus.Subscribe<TradeEvent>(domainEvent => TradeEvents.HandleAsync(domainEvent));
        CaptureBus.Subscribe<LootEvent>(domainEvent => LootEvents.HandleAsync(domainEvent));
        CaptureBus.Subscribe<StorageChange>(domainEvent => StorageEvents.HandleAsync(domainEvent));
        CaptureBus.Subscribe<GatheringRecord>(domainEvent => GatheringEvents.HandleAsync(domainEvent));
        var walletHandler = new WalletHandler(Profiles, ProfileState, JournalService, Sessions);
        CaptureBus.Subscribe<WalletChangedEvent>(async domainEvent =>
        {
            await walletHandler.HandleAsync(domainEvent).ConfigureAwait(false);
            UiDispatch.BeginInvoke(() =>
                (Application.Current.MainWindow?.DataContext as MainWindowViewModel)?.RefreshWallet());
        });

        SniperViewModel = new SniperViewModel();
        SettingsViewModel = new SettingsViewModel();
        CraftingViewModel = new CraftViewModel(refining: false);
        RefiningViewModel = new CraftViewModel(refining: true);
        CookingViewModel = new CookingViewModel();
        EnchantingViewModel = new EnchantingViewModel();
        LaborersViewModel = new LaborersViewModel();
        IslandViewModel = new IslandViewModel();
        TransportViewModel = new TransportViewModel();

        OptimizerStore = OpenStoreWithRecovery(Path.Combine(StoreDirectory, "optimizer.db"), "Optimizer",
            path => new OptimizerStore(path), recreateOnCorruption: false);
        Collector = new OpportunityCollector();
        Optimizer = new OptimizerService(ItemAllowed);
        Scanner = new DealScanner(
            Clock,
            cancellationToken => Collector.CollectAsync(cancellationToken),
            opportunity => Doability.Evaluate(opportunity, ActiveCharacter ?? new CharacterProfile(),
                ActiveCharacter?.Filters),
            () => AlertSettings,
            _ => Watchlist.ListRulesAsync(ActiveCharacter?.Name ?? "").GetAwaiter().GetResult(),
            Alerts);
        StorageHistoryViewModel = new StorageHistoryViewModel();
        GatheringViewModel = new GatheringViewModel();
        TradeMonitorViewModel = new TradeMonitorViewModel();
        LootLogViewModel = new LootLogViewModel();
        AlertCenterViewModel = new AlertCenterViewModel();
        WatchlistViewModel = new WatchlistViewModel();
        JournalViewModel = new JournalViewModel();
        OptimizerViewModel = new OptimizerViewModel();
        DashboardViewModel = new DashboardViewModel();

        var lifecyclePath = Path.Combine(StoreDirectory, "lifecycle.db");
        LifecycleStore = OpenStoreWithRecovery(lifecyclePath, "Lifecycle settings",
            path => new LifecycleSettingsStore(path), recreateOnCorruption: true);
        Lifecycle = await LoadSettingsWithRecoveryAsync(lifecyclePath, "Lifecycle settings",
            () => LifecycleStore.LoadAsync(cancellationToken), () => new LifecycleSettings(),
            cancellationToken).ConfigureAwait(true);
        var captureSettingsPath = Path.Combine(StoreDirectory, "capture.db");
        CaptureSettingsStore = OpenStoreWithRecovery(captureSettingsPath, "Capture settings",
            path => new CaptureSettingsStore(path), recreateOnCorruption: true);
        CaptureSettings = await LoadSettingsWithRecoveryAsync(captureSettingsPath, "Capture settings",
            () => CaptureSettingsStore.LoadAsync(cancellationToken), () => new CaptureSettings(),
            cancellationToken).ConfigureAwait(true);
        var retentionPath = Path.Combine(StoreDirectory, "retention.db");
        RetentionSettingsStore = OpenStoreWithRecovery(retentionPath, "Retention settings",
            path => new RetentionSettingsStore(path), recreateOnCorruption: true);
        var loadedRetention = await LoadSettingsWithRecoveryAsync(retentionPath, "Retention settings",
            () => RetentionSettingsStore.LoadAsync(cancellationToken), () => new RetentionSettings(),
            cancellationToken).ConfigureAwait(true);
        // On the first launch after an upgrade, retention.db did not exist yet. If the
        // store already holds old data, default to KeepForever and persist it before the
        // background service can prune. Run off the dispatcher because this reads every
        // retention-managed store once. A fresh install keeps the 365-day default.
        RetentionSettings = await Task.Run(() =>
            Retention!.ApplyFirstCreationSafetyAsync(
                RetentionSettingsStore.WasCreatedNow, RetentionSettingsStore,
                loadedRetention, DateTimeOffset.UtcNow, cancellationToken), cancellationToken)
            .ConfigureAwait(true);
        LoginStartup = new RegistryLoginStartup();
        // The installer can write the HKCU Run key before this database exists. Adopt
        // that choice on load so the first launch does not immediately delete it.
        if (LoginStartup.IsEnabled) Lifecycle.StartAtLogin = true;
        GameWatcher = new GameLifecycleWatcher(
            GameLifecycleWatcher.DetectGameProcess, () => Lifecycle, OnGameStarted, OnGameStoppedAsync);
        ApplyLoginStartup();
    }

    /// <summary>
    /// File/store context for the current startup step. Included in the failure dialog so a
    /// corrupt file is identifiable without leaking the raw SQLite/JSON provider exception.
    /// </summary>
    internal static string StartupContext { get; private set; } = "";

    /// <summary>
    /// Opens a file-backed store. A disposable store (the market cache) is deleted and retried
    /// on provider-level corruption; a durable store surfaces a friendly, file-named error so
    /// startup shuts down cleanly instead of showing raw provider text.
    /// </summary>
    internal static T OpenStoreWithRecovery<T>(string databasePath, string label,
        Func<string, T> factory, bool recreateOnCorruption)
    {
        StartupContext = $"{label} ({Path.GetFileName(databasePath)})";
        try
        {
            return factory(databasePath);
        }
        catch (Exception exception) when (IsCorruption(exception))
        {
            CaptureLog.WriteWarn(typeof(AppServices),
                $"{label} file '{databasePath}' is corrupt ({exception.GetType().Name}).");
            CaptureLog.WriteError(typeof(AppServices), exception);
            if (!recreateOnCorruption)
                throw new StartupStoreException(label, databasePath, "the database file is corrupt", exception);

            try
            {
                DeleteDatabaseFiles(databasePath);
                return factory(databasePath);
            }
            catch (Exception retry) when (IsCorruption(retry))
            {
                CaptureLog.WriteError(typeof(AppServices), retry);
                throw new StartupStoreException(label, databasePath, "the database file could not be recreated", retry);
            }
        }
    }

    /// <summary>
    /// Loads a settings row. A corrupt JSON value falls back to in-memory defaults so one bad
    /// column cannot abort startup; the file/store is always logged.
    /// </summary>
    internal static async Task<T> LoadSettingsWithRecoveryAsync<T>(string databasePath, string label,
        Func<Task<T>> load, Func<T> defaults, CancellationToken cancellationToken = default)
    {
        StartupContext = $"{label} ({Path.GetFileName(databasePath)})";
        try
        {
            return await load().ConfigureAwait(true);
        }
        catch (Exception exception) when (IsCorruption(exception))
        {
            CaptureLog.WriteWarn(typeof(AppServices),
                $"{label} file '{databasePath}' has a corrupt settings value ({exception.GetType().Name}); using defaults.");
            CaptureLog.WriteError(typeof(AppServices), exception);
            return defaults();
        }
    }

    // Only a genuinely corrupt (11) or non-database (26) file may be recreated. BUSY,
    // FULL, IOERR, READONLY, CANTOPEN and friends are operational failures: deleting a
    // valid store for one would lose all of the user's data.
    private static bool IsCorruption(Exception exception) =>
        exception is JsonException
        || (exception is SqliteException sqlite && sqlite.SqliteErrorCode is 11 or 26);

    private static void DeleteDatabaseFiles(string path)
    {
        foreach (var candidate in new[] { path, path + "-wal", path + "-shm" })
        {
            try { if (File.Exists(candidate)) File.Delete(candidate); }
            catch (Exception exception)
            {
                CaptureLog.WriteWarn(typeof(AppServices), $"Could not delete '{candidate}': {exception.Message}");
            }
        }
    }

    /// <summary>Friendly startup failure: file/store context, never raw provider text.</summary>
    internal static string DescribeStartupFailure(Exception exception)
    {
        if (exception is StartupStoreException) return exception.Message;
        var context = string.IsNullOrEmpty(StartupContext) ? "AlbionProfit services" : StartupContext;
        return exception is SqliteException or JsonException
            ? $"A data file could not be read while starting AlbionProfit ({context}). " +
              "The file may be corrupt; details are in the diagnostic log."
            : $"{exception.Message}\n(Context: {context})";
    }

    /// <summary>Friendly wrapper carrying the file path; the provider detail stays in the log.</summary>
    internal sealed class StartupStoreException : Exception
    {
        internal StartupStoreException(string label, string path, string reason, Exception inner)
            : base($"{label} ('{path}') could not be opened: {reason}. AlbionProfit cannot continue startup. " +
                   "Provider detail is in the diagnostic log.", inner)
        {
        }
    }

    /// <summary>
    /// Creates a runtime data directory and, on Windows, restricts its DACL to the current
    /// user, SYSTEM and Administrators. Existing folders are tightened in place so a portable
    /// copy that inherited BUILTIN\\Users:Modify cannot expose market/profile data. Files are
    /// never deleted, so upgrades keep their data; new files inherit the restrictive DACL.
    /// </summary>
    internal static void EnsurePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows()) return;
        RestrictDirectoryAcl(path);
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictDirectoryAcl(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            var security = info.GetAccessControl();
            // Detach from the parent DACL and drop every explicit rule, then grant only the
            // three principals the app actually needs. This resets a too-loose DACL on an
            // existing upgrade folder without touching the files inside it.
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier))
                         .Cast<FileSystemAccessRule>().ToArray())
                security.RemoveAccessRule(rule);

            const FileSystemRights full = FileSystemRights.FullControl;
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            if (WindowsIdentity.GetCurrent().User is { } owner)
                security.AddAccessRule(new FileSystemAccessRule(owner, full, inherit, PropagationFlags.None,
                    AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), full, inherit,
                PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), full, inherit,
                PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        catch (Exception exception)
        {
            // ACL hardening is defence in depth: an unusual volume must not stop startup.
            CaptureLog.WriteWarn(typeof(AppServices), $"Could not restrict ACL on '{path}': {exception.Message}");
        }
    }

    /// <summary>Persists opt-in lifecycle settings and applies the HKCU login entry.</summary>
    public static async Task SaveLifecycleSettingsAsync(LifecycleSettings settings,
        CancellationToken cancellationToken = default)
    {
        await LifecycleStore.SaveAsync(settings, cancellationToken).ConfigureAwait(true);
        Lifecycle = settings;
        ApplyLoginStartup();
    }

    /// <summary>Persists the capture-at-launch preference (separate from lifecycle automation).</summary>
    public static async Task SaveCaptureSettingsAsync(CaptureSettings settings,
        CancellationToken cancellationToken = default)
    {
        await CaptureSettingsStore.SaveAsync(settings, cancellationToken).ConfigureAwait(true);
        CaptureSettings = settings;
    }

    /// <summary>Persists retention days / keep-forever (ON by default, keep-forever off).</summary>
    public static async Task SaveRetentionSettingsAsync(RetentionSettings settings,
        CancellationToken cancellationToken = default)
    {
        await RetentionSettingsStore.SaveAsync(settings, cancellationToken).ConfigureAwait(true);
        RetentionSettings = settings;
    }

    public static void ManualStartCapture() => _captureAutoStart?.ManualStart();

    public static void ManualStopCapture() => _captureAutoStart?.ManualStop();

    /// <summary>Honest failure for the unimplemented raw-socket backend.</summary>
    internal const string SocketsNotImplementedMessage =
        "Raw-socket capture is not implemented yet; choose Npcap.";

    /// <summary>
    /// Registers the real Npcap backend and the honest Sockets placeholder. The optional
    /// factory seam lets headless tests exercise factory selection without Npcap.
    /// </summary>
    internal static void RegisterCaptureProviders(CaptureHost host, Action<byte[]> onPayload,
        Func<ICaptureBackend>? npcapFactory = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(onPayload);
        Func<ICaptureBackend> backendFactory = npcapFactory ?? (() => new NpcapCaptureBackend());
        host.RegisterProvider(CaptureProviderKind.Npcap,
            () =>
            {
                var backend = backendFactory();
                IPacketProvider provider = new BackendPacketProvider(backend, onPayload);
                // The no-traffic watchdog fires after Start; forward its specific
                // diagnostic to the host so Settings can show why capture is idle.
                if (backend is NpcapCaptureBackend npcap)
                    npcap.NoTrafficWarning += (_, message) => host.ReportBackendDiagnostic(message, provider);
                return provider;
            });
        host.RegisterProvider(CaptureProviderKind.Sockets,
            () => throw new InvalidOperationException(SocketsNotImplementedMessage));
    }

    private static void ApplyLoginStartup()
    {
        if (Lifecycle.StartAtLogin) LoginStartup.Enable("--minimized");
        else LoginStartup.Disable();
    }

    public static Task MarkTakenAsync(string kind, string itemId, double silver) =>
        JournalService.AddAsync(new JournalEntryInput(kind, DateTimeOffset.UtcNow,
            Sessions.CurrentCharacter, Sessions.CurrentSessionId, itemId, 1, silver, 0, "taken"));

    public static Task MarkPlacedAsync(string kind, string itemId, double silver) =>
        JournalService.AddAsync(new JournalEntryInput(kind, DateTimeOffset.UtcNow,
            Sessions.CurrentCharacter, Sessions.CurrentSessionId, itemId, 1, 0, silver, "placed"));

    public static async Task SaveAlertSettingsAsync(AlertSettings settings,
        CancellationToken cancellationToken = default)
    {
        await AlertSettingsStore.SaveAsync(Account.Server, settings, cancellationToken).ConfigureAwait(true);
        AlertSettings = settings;
        AlertSettingsChanged?.Invoke(null, EventArgs.Empty);
        Scanner?.ResetTimer(); // a changed scan interval takes effect immediately
    }

    public static void StartBackgroundServices()
    {
        Retention?.Start();
        // Capture starts by default. A missing backend is reported, not thrown, and
        // the rest of the toolkit continues from REST/market data.
        _captureAutoStart?.TryStart(CaptureSettings.StartCapture);
        GameWatcher.StartMonitoring();
        Scanner.StartMonitoring();
        _snapshotCts ??= new CancellationTokenSource();
        _snapshotTask ??= Task.Run(() => Snapshots.RunAsync(Catalog, HotSetProvider, _snapshotCts.Token));
    }

    public static async Task StopBackgroundServicesAsync()
    {
        Retention?.Stop();
        GameWatcher.Dispose();
        Alerts.Dispose();
        Scanner.StopMonitoring();
        _snapshotCts?.Cancel();
        if (_snapshotTask is not null)
        {
            try { await _snapshotTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception) { /* shutdown must not block on a background refresh */ }
        }
        _snapshotCts?.Dispose();
        _snapshotCts = null;
        _snapshotTask = null;
        if (AodpUploader is not null)
        {
            await AodpUploader.DisposeAsync().ConfigureAwait(true);
            AodpUploader = null;
        }
    }

    /// <summary>Checkpoints every SQLite database so shutdown never loses journal data.</summary>
    public static async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        await Task.Run(SqliteDatabase.CheckpointAll, cancellationToken).ConfigureAwait(false);
    }

    private static void OnGameStarted()
    {
        if (!Capture.IsRunning)
        {
            _captureAutoStart?.TryStart(CaptureSettings.StartCapture);
            LastLifecycleMessage = LastCaptureMessage;
        }
        Application.Current?.Dispatcher.Invoke(() =>
        {
            // The game came back during the close countdown: cancel it explicitly so
            // the pending shutdown callback never fires while the game is running.
            CancelCloseCountdown();
            if (Application.Current.MainWindow is { } window)
            {
                window.Show();
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
            }
        });
    }

    private static async Task OnGameStoppedAsync()
    {
        Capture.Stop();
        // Do not close the journal session here: the app may keep running (CloseWithGame
        // off, or the countdown cancelled). App.xaml.cs's shutdown path owns that close,
        // so later journal writes keep a valid session id. Capture stop and the SQLite
        // checkpoint still run on every game stop.
        await FlushAsync().ConfigureAwait(true);
        LastLifecycleMessage = "Albion closed; capture stopped and journal flushed.";
        if (!Lifecycle.CloseWithGame) return;

        Application.Current?.Dispatcher.Invoke(() =>
        {
            // Close the window (not Application.Shutdown) so Window_Closing can
            // await ExitAsync: direct Shutdown stops the dispatcher and loses the
            // journal session close and checkpoint.
            var countdown = CountdownWindow.Show(5, () => Application.Current?.MainWindow?.Close());
            countdown.Closed += (_, _) =>
            {
                if (ReferenceEquals(_countdownWindow, countdown)) _countdownWindow = null;
            };
            _countdownWindow = countdown;
        });
    }

    /// <summary>Cancels a pending close-with-game countdown without shutting down.</summary>
    private static void CancelCloseCountdown()
    {
        var countdown = _countdownWindow;
        if (countdown is null) return;
        _countdownWindow = null;
        // Cancel must stop the timer even before the window has finished loading;
        // otherwise its callback can still fire and shut the app down.
        countdown.Cancel();
    }

    /// <summary>Adds an inspected row to the watchlist and folds it into the hot set.</summary>
    public static async Task RefreshWatchlistHotSetAsync(CancellationToken cancellationToken = default)
    {
        _watchlistIds = await Watchlist.ListAsync(cancellationToken).ConfigureAwait(false);
        RefreshHotSet();
    }

    public static async Task AddToWatchlistAsync(string itemId, string city = "", int quality = 1,
        CancellationToken cancellationToken = default)
    {
        await Watchlist.AddRuleAsync(new WatchRule(ActiveCharacter?.Name ?? "", itemId, quality, city, 0, 0),
            cancellationToken).ConfigureAwait(true);
        _watchlistIds = await Watchlist.ListAsync(cancellationToken).ConfigureAwait(false);
        RefreshHotSet();
    }

    public static void RefreshHotSet()
    {
        // Runs on the capture pump: take a consistent copy rather than enumerating the
        // UI-bound character collection (or its dictionaries) while it is being edited.
        var snapshot = ProfileStateAccess.SnapshotActive(ProfileState, Sessions?.CurrentCharacter);
        var derived = snapshot is null ? [] : ProfileHotSet.Derive(Catalog, snapshot, 250);
        RefreshHotSet(derived);
    }

    /// <summary>
    /// Installs a hot set composed from explicit profile-derived ids and the watchlist
    /// ids already loaded. This overload is the headless seam: it lets tests refresh the
    /// hot set without a live capture, profile store or item catalogue.
    /// </summary>
    internal static void RefreshHotSet(IReadOnlyList<string> derivedIds) =>
        _hotSet = ComposeHotSet(derivedIds, _watchlistIds);

    /// <summary>
    /// Watchlist ids FIRST, then profile-derived ids, de-duplicated and capped at 500.
    /// Putting watched items ahead of the derived set keeps them inside the collector's
    /// top-20 price cut (and every view's top-150 read) rather than appending them behind
    /// up to 250 derived ids where ranking could hide them from alerts and the optimizer.
    /// </summary>
    internal static IReadOnlyList<string> ComposeHotSet(
        IReadOnlyList<string> derivedIds, IReadOnlyList<string> watchlistIds) =>
        watchlistIds.Concat(derivedIds).Distinct(StringComparer.Ordinal).Take(500).ToArray();

    /// <summary>Seam for the ported capture: auto-switch uses detected, manual selection does not.</summary>
    public static void OnCharacterDetected(string characterName) => Sessions.DetectedChange(characterName);
}
