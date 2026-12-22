# Agent guide

AlbionProfit is a local Windows market tool for Albion Online (Europe). See README.md for the goal, layout and build commands. The app is a native .NET 8 / C# WPF application; there is no web UI.

## Product rules

- Europe is the default server; keep it configurable rather than hard-coded across modules.
- Alerts appear in the app only. No desktop notifications. All processing is local except optional AODP market-data upload: the per-install `UploadToAodp` toggle is ON by default, and only market prices and orders captured from the game are sent to AODP's documented public ingest. Never upload character identity, wallet, storage, loot, journal or session data. This supersedes the earlier decision to drop AODP uploads.
- No build/equipment stats or tips, no kill data.
- English UI in v1.
- Our code is GPL-3.0. Reuse MIT datasets with attribution and their notice. Porting GPL-3.0 source (Statistics Analysis) is allowed under the same license; preserve its notices and attribution.
- Keep machine-, harness- and environment-specific details out of committed files.

## Where things live

- `src/AlbionProfit.App/Data/`: AODP client, rate limiter, SQLite market cache, snapshots, dataset downloader, item catalogue and watchlist.
- `src/AlbionProfit.App/Calc/`: flip/sniper/craft/refining/cooking/enchant/labourer/island/transport calculators, opportunity collector, optimizer and store, snapshot/Black Market scanners, craft and island catalogs, history statistics.
- `src/AlbionProfit.App/Capture/`: Photon parser/protocol ported from Statistics Analysis (GPL-3.0), event bus, host and handlers.
- `src/AlbionProfit.App/SqliteDatabase.cs`: one connection/gate per store, pragma modes, migration helper and the shutdown checkpoint registry. `Services/ModuleCatalog.cs`: ordered module metadata with view factories.
- `src/AlbionProfit.App/Views/`, `Styles/`, `Common/`: native WPF shell ported or adapted from Statistics Analysis (GPL-3.0); each ported file carries an origin header.
- `src/AlbionProfit.App/Profile/`: account settings, per-character profiles, gameinfo resolver and `CharacterSessionTracker`.
- `src/AlbionProfit.App/Journal/`: journal store. Its schema is a durable contract.
- `data/`: downloaded datasets (JSON gitignored); sources and licenses are in `data/ATTRIBUTION.md`. `cache/` and `store/` are runtime state and gitignored.
- `installer/`: WiX per-user MSI (`Product.wxs`, `AlbionProfit.Installer.wixproj`), install/Npcap helper scripts and `build-installer.ps1`; `artifacts/` holds the MSI, helpers and portable ZIP.

## Capture invariants

`CaptureReceiver` is the only producer of character and market-order domain events; handlers go through `EventBus`. Character detection auto-switches the active session. Manual selection still works when no capture is running. Market orders feed `ObserveLiveOrderAsync` with the character active at the time.

`WalletChangedEvent` has a handler that updates the character and journal, but no in-game producer yet. The wallet event opcode is pending live validation (see the game-dependent list below). Capture backends are injected through `ICaptureBackend`. The Npcap and raw-socket implementations still need the SA packet libraries and in-game verification. Every ported file keeps its GPL-3.0 origin header.

Capture starts at launch by default from the persisted `capture.db` preference (`StartCapture`, ON by default), including minimized/tray starts. Manual Stop suppresses further auto-start for that run. A missing or denied backend is reported in Settings while the REST-driven toolkit stays usable. This is independent of the opt-in game lifecycle automation.

## History invariants

Storage and gathering handlers stamp active character/session, persist in `history.db` and mirror storage balances into `MaterialsOnHand` for doability. Gathering is valued through cleaned prices and writes a Journal entry; storage changes are balance facts, not P&L. Parsers are adapted from Statistics Analysis (GPL-3.0) with origin headers and need in-game packet validation for item/city extension keys.

## Capture event invariants

Trade and loot handlers stamp every event with the character and session active at that moment, persist it in `events.db`, and write one Journal entry each. Loot is deduplicated for 120 seconds by looter/victim/item/quantity bucket; a material price change or a new bucket creates a new event. Parsers are adapted from Statistics Analysis (GPL-3.0) with origin headers; live operation codes are configurable and unverified until in-game validation.

## Alert invariants

Alerts are in-app only. `DealScanner` applies doability and per-account thresholds before raising; `AlertCenter` deduplicates by module/item/target until profit changes materially. Dismiss and snooze never delete the underlying opportunity. Watchlist rules are per character and also feed the hot set.

## Price invariants

No view or calculator reads raw asks: `MarketStore.GetQuotesAsync` cleans sell and buy prices through `PriceCleaner` using stored monthly normals. The snapshot universe includes module-required ids (runes/souls/relics, farm inputs, `@N` enchantment ids), and a view must show a missing-price state instead of a profit when a required price is absent. `SnapshotService.RefreshNormalsAsync` rebuilds those normals from daily history. Quality expectations, stability replay and channel choice are pure helpers in `Calc/` so they remain testable without the UI.

## Filter and wallet invariants

All price inputs pass through `PriceCleaner` before they reach a calculator or table; stale orders are ignored. Profile caps/specs are keyed by the seven `ProfileCategories` groups (which map the 39 dataset categories); a zero spec level means "not learned" and is never persisted as a level. Premium defaults off per character. The account default tax rate is authoritative. Every calculator clamps it into the legal 4% to 8% band and Premium caps it at 4%. The 2.5% setup fee applies to each posted leg and rounds up once on its gross. `DoabilityService` applies only the per-character switches that are enabled, and never drops a reason: hidden rows can be revealed. Wallet changes from capture update the character and write a Journal entry.

## Lifecycle invariants

All lifecycle settings default off and persist per install. `GameLifecycleWatcher` uses the injected process probe and only acts when "start with game" is on. The exit path must stop capture, close the active journal session and checkpoint SQLite before any shutdown; the countdown is cancellable. Login startup uses only the HKCU Run key with `--minimized`, never admin or a desktop notification. A game stop only stops capture and checkpoints. It never closes the journal session, which happens solely on real application shutdown after draining the capture EventBus.

A per-user Global single-instance mutex guards startup and signals the running window to restore. A startup progress window covers the first dataset download and `RegisterApplicationRestart` restores after a silent upgrade. A failed first dataset load leaves the shell running with an empty catalog and offline status. Shutdown cleanup (journal operation cancel, bus drain, session close, checkpoint) is awaited before `Shutdown` so the dispatcher is never blocked. The close-with-game countdown closes the window rather than calling Shutdown directly.

Stale sessions for every character are closed before new ones open, session writes require a non-empty session id, and the session close gate is time-bounded. Profile mutations are applied under `ProfileStateAccess` before persistence so capture threads never save stale or half-mutated characters. The first lifecycle probe is a baseline (no show/activate), and restarting the game cancels a pending close countdown.

## Optimizer invariants

Modules emit `Opportunity`, never their own result types, to the collector. `OptimizerService` alone normalizes and scores; risk and effort reduce a score, confidence and data age discount it, and the active profile's tier/enchant caps filter items before scoring. Weights live per account and character in `OptimizerStore`; presets are named snapshots of those weights.

## Craft math invariants

`CraftingCalculator` owns all craft/refining math; `RefiningCalculator` only sets the refining flag. `PB` is 18 or the hideout bonus, plus daily, plus 59 for focus, plus 15 specialty (40 for refining) only outside a hideout; `RRR = PB / (100 + PB)`. Only refined resources get the RRR refund. Station fee is item value × 0.1125 × fee per 100 nutrition / 100 × batch, rounded up once per order. Focus cost is base focus / 2^(efficiency/10000), halving every 10,000 efficiency points. Premium replenishes 10,000 focus over 24 h up to a 30,000 point cap. Missing item values mean the fee is excluded and labelled, never fabricated.

## Market math invariants

`FlipCalculator` is the only place that computes flip profit. Sales tax comes from the account rate, clamped into the 4% to 8% band and capped at 4% under Premium. TaxResolver.RateFor applies that rule in every module. The 2.5% setup fee applies to each posted leg, buy or sell, and rounds up once on its gross. Filled orders pay no setup fee. ROI is net profit divided by buy price; silver/hour uses a configurable round-trip time. Every opportunity passes volume, age, tier/enchant and troll-median filters before it reaches a view. Black Market flips use orderbook orders when the snapshot is stale.

## Data pipeline invariants

All AODP traffic goes through `AodpClient`. `SnapshotService` decides what to request; it never writes quotes directly. A live observation marks a key fresh in `market_freshness`, and REST must skip fresh keys and keep the live row. On-demand reads are coalesced by their id/query signature. The server stays a config value with Europe as the default.

## UI shell

Native WPF on `net8.0-windows` with `UseWPF`; the web project is gone. The shell mirrors Statistics Analysis: borderless chrome where the header background is a native caption (drag, double-click maximize and Windows snap when the OS enables it) while interactive controls stay client-clickable, min/max/close, native resize edges via `WM_NCHITTEST`, a ~90px status header (server, character, capture state, location, each with a status dot), a collapsible left navigation (icon + label tabs folding to icons, short Title Case labels with descriptions in `ModuleItem.Description`, UIA names bound to `Title`), content area and footer.

Palette: `#1D2329` background, `#181E24` / `#14191F` surfaces, `#323B44` borders, `#F3F6F8` text, `#3AA6E8` accent, red/green/orange semantics. Every view, including the Journal, is WPF. Dark implicit control templates live in `Styles/Controls.xaml` (merged after `Colors.xaml` and `Converters.xaml`): Button/TextBox/ComboBox/CheckBox/ScrollBar/ToolTip/DataGrid plus named `PrimaryButtonStyle`, `SecondaryButtonStyle`, `DangerButtonStyle`, `GhostButtonStyle`, `ToggleButtonBaseStyle` and `StatusTextStyle` (failure words turn the status red). Views must not override grid backgrounds or re-declare the shared column-header style; grids use `Background.3` with `Background.2`/`Background.4` rows. Toolbars use `WrapPanel` so every action is reachable at the 1000 DIP minimum width, and empty grids show a `DataTrigger`-driven invitation rather than a black void.

## Character and session invariant

Account settings are shared; character settings are per name. `CharacterSessionTracker` owns the active character: a detected in-game change always wins over a manual pin, closes the previous character's session, starts a new one, updates the header, refreshes the hot set and stamps later events. Journal rows and period buckets carry the character and session; combined views sum across characters but never mix sessions. Capture integrations implement `ICharacterChangeSource` and call `ObserveLiveOrderAsync(..., characterName)`.

## Sourced constants and trade preferences

`docs/research/sourced-constants.md` maps every corrected constant to its wiki/source value. Island crop math uses 9 plants/plot, wiki seed returns, per-tier watering focus (interpolation labelled an estimate), earthworm byproduct and city bonuses; Premium crop doubling is an off-by-default toggle. Crafting/cooking use RRR on all returnable inputs, per-batch station fees with T1/T2 exemption, per-unit focus for potions/food, city-mapped refining specialty, and journal sale tax. Labourer yield/happiness/capacity follow the wiki; the invented 100-silver upkeep is gone. Tax and setup are additive on gross and each rounds up once per order. Pastures sell one grown animal plus separately priced products, offspring and meat. Every farm animal grows in a fixed 44 h, or 22 h with Premium. Only horses and oxen scale by tier, at 44/92/140/188/236/284 h from T3 to T8, halved with Premium. Premium focus income adds 10,000 focus per 24 h to the stored pool.

Every calculator resolves buy/sell channels through `TradePreferences` with Instant as the default on both sides, and source/target cities per character (island defaults both legs to the island city). Global channels live on `AccountSettings`, per-calculator overrides on `CharacterProfile`; both persist. Captured and manual trades feed `ActualTradeStore`; `Opportunity` carries estimated profit plus an optional actual-profit basis. Prices prefer a live captured quote over the snapshot inside its freshness window, and stale/age information is surfaced rather than silently used.

Still needing in-game verification: Black Market sales tax and normal/cap, station and focus per batch, T3 food exemption, refining +40 display, potion batch 10 and earthworm rate, Premium island doubling and Brecilien bonus.

## Performance invariants

Startup builds module metadata only. View models and views are created on first selection and activated there. Heavy work (journal page loads and CSV export, migration bucket rebuild, retention) runs off the dispatcher; only the final observable mutation is marshalled back. Journal range queries use the `(year, ts_ms)` / month indexes, retention deltas period buckets instead of rebuilding them, and summary/ranking/bucket figures come from SQL aggregates while grids stay capped at 500 rows.

Optimizer and Dashboard share one ranked result. Market quote reads are off the UI thread or cached by item set; freshness rules still suppress stale quotes. Never remove features or data to make these paths faster.

## Shared infrastructure invariants

Island crop math follows the wiki Crops table: 9 plants per plot, per-tier base and watered seed returns, spec-derived watering focus, Premium crop doubling, and Brecilien/Lymhurst crop bonuses. Calculators never show a margin computed from a missing price. Island yield uses 9 plants per plot with per-tier seed returns and activity-specific bonus cities. Hostile Photon values are rejected before publication.

AODP body reads have both per-read and overall deadlines. Snapshot coalescing and dataset downloads are bounded. Failed dataset downloads retry once before offline fallback, hashes come from the shipped manifest, and snapshot coalescing entries always settle so no dead keys remain.

One version in `Directory.Build.props` feeds the assembly and the MSI/ARP entry. The installer's HKCU Run value is adopted on first load. Background diagnostics go to a rolling `%LOCALAPPDATA%\AlbionProfit\logs\app.log`, not just `Debug.WriteLine`. Every SQLite store composes one `SqliteDatabase` instead of opening its own connection, gate and pragmas. Each store keeps its original pragma mode (some WAL with synchronous NORMAL, some WAL only, lifecycle settings none) and its own SQL, migrations and gate scope. File-backed databases register for `SqliteDatabase.CheckpointAll()`, so shutdown checkpoints live stores rather than a hard-coded filename list.

Time-dependent stores take `ITimeSource` and initialize any clock-relative window from it, never from `DateTimeOffset.UtcNow`. All journal writes, including character session start and close, go through `JournalService`; `JournalStore` remains the storage adapter. The shell builds navigation from `ModuleCatalog` records (title, glyph, description, view model, view factory), and view code-behind contains no business refreshes. Selection behaviour lives in the view model. `IEventBus.PublishAsync` documents its bounded-queue contract: a refused handler delivery is dropped, the task completes after accepted handlers run and refused deliveries are accounted for, `DroppedCount`/`PublishedCount` count events (not handler deliveries) with at least one refusal/acceptance, so a completed task is not proof that every handler ran.

## Installer invariants

The WiX MSI is per-user (no `ALLUSERS`) and installs to `%LOCALAPPDATA%\Programs\AlbionProfit` without admin. The published app is self-contained, so setup has no .NET Desktop Runtime prerequisite and one MSI leaves a fresh Windows machine able to run the app. It authors the full Apps & features entry under `HKCU\...\Uninstall\[ProductCode]` (display fields, icon, size, install location, quiet and normal uninstall commands); Windows may mirror a second entry under HKLM, and both share the product code so uninstalling from either removes both. It owns only program files; `store\*.db` and `cache\` are created at runtime and survive upgrades and uninstall.

The Start Menu shortcut is always installed. The desktop shortcut and the HKCU Run entry (`--minimized`) are optional public properties (`INSTALLDESKTOP_SHORTCUT`, `RUNATLOGIN`) that default off. Npcap is never bundled; the setup installs Npcap when missing by downloading and verifying the official pinned installer. The MSI runs `Install-Npcap.ps1 -Auto`, which checks the official uninstall keys, downloads `https://npcap.com/dist/npcap-1.90.exe`, verifies its Authenticode signature, and launches it with Npcap's own UAC prompt. A decline or failed verification leaves the MSI complete and the app reports the missing backend in Settings while the REST-driven toolkit stays usable. The app never requests elevation at runtime, and an elevated game needs elevated capture. `build-installer.ps1` is the single entry point for the MSI, helper scripts and portable ZIP; the `v*` release workflow attaches all four artifacts.

## Retention invariant

Captured events, storage/gathering history and expired closed journal sessions (with their entries and buckets) are pruned on startup and daily; default retention is 365 days with a Keep-forever toggle. Open sessions and market data are never deleted. Period buckets are maintained incrementally and rebuilt only on schema migration or first open of an older database, not on every start. The journal service is unlimited by default; the grid pages 500 rows at a time with Load more, while summaries and CSV exports always cover every row.

When retention.db is created for the first time on a store that already holds data older than the default cutoff, Keep-forever is turned on and saved before the first prune runs. An upgrade therefore never deletes a user's old trades, loot, storage or journal entries before the user explicitly opts in. A fresh install with no old data keeps the 365 day retention on default. A diagnostic log line records why Keep-forever was enabled.

## Journal invariant

All journal writes go through `JournalService`, which stamps kind, character, session, UTC timestamp and both realized and projected silver. Period totals for session/month/year/all-time are maintained per character in `journal_period_totals` and rebuilt on edit/delete; combined totals sum across characters. Manual edits use a group id so both legs of a logical entry can be changed or removed together. CSV export/import must round-trip the filtered set. A new module records entries through `JournalStore`, never by writing SQLite directly. Any change to this schema must preserve the ability to aggregate by period without a migration.

## Remaining game-dependent validation

Every code-level finding from the five audit batches has been re-checked against the code and closed, including Protocol18 length-prefix caps and remaining-byte validation, strict compressed-integer decoding, `Protocol18Stream` range validation, and the quality-value, island-city, whole-journal and opportunity data-age work from earlier increments. The only items still open need a live game to verify:

- Real Npcap and raw-socket capture backends: the ported Statistics Analysis packet libraries and a running Albion client are needed to exercise them end to end. The `ICaptureBackend` seam and a fake provider are in place and tested.
- Live Photon operation codes and parameter layouts for the trade, loot, storage, gathering, character, market-order and wallet decoders. Codes are configurable; their values are unverified until captured in game. `WalletChangedEvent` currently has a handler but no producer.
- Item and city extension keys used by the history and loot parsers need in-game validation.
- Daily bonus reset at 10:00 UTC and the nine-days-in-ten (9:1) frequency of the 10% day. The 20% day is an explicit override, not assumed by default.

## Verification

A task is done when both commands pass from the repository root:

```bash
dotnet build AlbionProfit.sln
dotnet test AlbionProfit.sln
```

New data-layer behaviour needs a unit test with an injected fake HTTP handler or fake clock. Tests must not hit AODP or require a live network connection. Fake-clock tests advance time through `FakeTimePump` (a short real delay between steps); `Task.Yield()` can outrun the async waiter and leave it blocked on a delay nobody advances.
