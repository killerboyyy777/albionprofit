# AlbionProfit

A local Windows tool that answers one question for a single Albion Online character on the Europe server: what is the most profitable thing I can do right now? It combines daily AODP market snapshots with an optional live feed from `albiondata-client`, and reproduces the useful parts of paid market tools for free.

## Scope

- Europe server by default; the server stays a configuration value.
- One local app: a C# core with a native WPF UI on .NET 8, all in one language.
- Processing is local apart from the AODP market-data upload. Alerts are in-app only.
- Live market data starts with albiondata-client. The Photon capture stack feeds the same pipeline and uploads captured market prices and orders to AODP by default. The `UploadToAodp` setting turns that off; only market data is ever sent, never character, wallet, storage, loot, journal or session data.
- Out of scope for now: build/equipment stats and tips, kill data, other servers, desktop toast notifications.

## Current status

The AODP data layer, snapshot pipeline, item catalogue and native WPF shell are in place. All item calculators, the combined Optimizer and Dashboard, the Journal, deal scanner and alert center, and the captured trade, loot, storage and gathering handlers are in place too.

The shell is native WPF: `MainWindow.xaml`, `Styles/Colors.xaml`, `MainWindowStyles.xaml`, `TabControlStyles.xaml`, the window-button style and the window-chrome controller were ported or adapted from Statistics Analysis (GPL-3.0). It keeps its borderless chrome, status header, collapsible left navigation, footer and dark blue-gray palette.

Tabs: Alerts, Watchlist, Dashboard, Flipper, Black Market, Sniper, Crafting, Refining, Cooking, Enchanting, Laborers, Island, Transport, Optimizer, Journal, Trades, Storage, Gathering, Loot, Profile, Settings. Each tab has a short Title Case label; the full module description lives in its tooltip.

Live capture operation codes and synthetic payload extension keys still need validation with the game running; everything is testable headless until then.

## Layout

```
src/AlbionProfit.App     WPF shell and C# core (data, profile, calculators, scanner, journal)
  Calc/                  flip calculator, snapshot scanner, Black Market scanner, history stats
  Capture/               ported Photon parser/protocol, event bus, capture host and handlers
  Views/Styles/Common    shell ported/adapted from Statistics Analysis (GPL-3.0)
data/                    static datasets, downloaded once on demand (gitignored JSON)
tests/AlbionProfit.Tests xUnit tests
cache/                   disposable market snapshots (SQLite, gitignored)
store/                   durable user data: journal, profile (SQLite, gitignored)
```

## Install

AlbionProfit installs per user, without admin rights. Both artifacts are self-contained: no .NET Desktop Runtime is needed.

### installer (recommended)

One MSI installs everything. The app is published self-contained, so there is no .NET runtime prerequisite and no second runtime bootstrapper; setup also runs `Install-Npcap.ps1 -Auto` to install Npcap when it is missing.

1. Download `AlbionProfitSetup.msi` and `Install-AlbionProfit.ps1` from a release into the same folder.
2. Run `powershell -ExecutionPolicy Bypass -File Install-AlbionProfit.ps1`. It asks about a desktop shortcut and start-at-login (both optional, both off by default) and runs the MSI silently.
3. The app is installed to `%LOCALAPPDATA%\Programs\AlbionProfit`, gets a Start Menu shortcut, and is registered under `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\<ProductId>` with display name/version, publisher, icon, size, install location and quiet/unquiet uninstall commands. It appears under Settings → Apps → Installed apps like any other program. Repair and uninstall use the standard Windows entry. (Windows may also mirror an entry under `HKLM\...\Uninstall`; both point at the same product code, so uninstalling from either removes both.) Uninstall removes the program, shortcuts and the optional Run key; your journal, profile and settings under `store\/*.db` are left in place.

You can also run the MSI directly and set `INSTALLDESKTOP_SHORTCUT=1` / `RUNATLOGIN=1` as public properties, or remove it with `msiexec /x` / the Settings entry.

### portable ZIP

Download `AlbionProfit-win-x64.zip`, unzip it anywhere in your user profile and run `AlbionProfit.App.exe`. There is no Start Menu entry or Apps listing; delete the folder to remove it. This is the same single-file publish the installer wraps.

### what needs admin, exactly once

Only the Npcap packet-capture driver needs elevation, and only if it is not already installed. Npcap free edition is never bundled. The MSI runs `Install-Npcap.ps1 -Auto` when Npcap is missing: it downloads the version-pinned official installer `https://npcap.com/dist/npcap-1.90.exe`, verifies its Authenticode signature, and launches it with Npcap's own UAC prompt. That UAC prompt from Npcap may appear once during setup; approving it leaves a fresh Windows machine ready for live capture in the same install step.

Declining the UAC prompt, being offline, or a failed signature check leaves the MSI complete. AlbionProfit stays installed and usable from REST data, and Settings shows a missing capture backend diagnostic with the [official Npcap download](https://npcap.com/#download) link. The runtime app never asks for elevation and captures without admin when Npcap's default "restrict to admins" option was left unchecked.

If the game itself is run elevated, its traffic is not visible to a non-admin capture client, so capture needs elevation too.

Without Npcap, everything except the live feed works with no admin: AODP market data, snapshots, all calculators, the Optimizer/Dashboard, Journal, watchlist, alerts and history views. A missing or denied backend is reported in-app at startup (including minimized/tray starts) and never blocks the UI.

The first start needs network access to download the reference datasets and bootstrap a small price snapshot. Once cached, a later data-feed failure is reported in-app and the app continues with cached prices.

### build the installer

Requires only the .NET 8 SDK; WiX is restored from NuGet by the `.wixproj` (Inno Setup is not required).

```bash
powershell -ExecutionPolicy Bypass -File installer/build-installer.ps1
```

This publishes the existing compressed single-file `win-x64` app, builds the per-user MSI and writes both release artifacts to `artifacts/`: `AlbionProfitSetup.msi` (+ the two helper scripts) and `AlbionProfit-win-x64.zip`.

## Build, test and publish (development)

Requires the .NET 8 SDK.

```bash
dotnet build AlbionProfit.sln
dotnet test AlbionProfit.sln
dotnet publish src/AlbionProfit.App/AlbionProfit.App.csproj -c Release -p:PublishProfile=win-x64 -o publish
```

The publish profile produces a self-contained, compressed single-file Windows executable with trimming disabled (WPF is not trim-safe). `installer/build-installer.ps1` builds both release artifacts from it. Tagging a commit `v*` triggers the release workflow, which runs that script and attaches the installer and portable ZIP to a GitHub release. No release is created until the tag is pushed.

## Release notes

### v0.1.0 (pending the in-game test)

Artifacts attached by the `v0.1.0` tag:

- `AlbionProfitSetup.msi`: one per-user installer, no admin for the app; self-contained with no .NET runtime needed; listed in Settings → Apps, with a Start Menu shortcut, optional desktop shortcut / run-at-login, and automatic Npcap setup when missing.
- `Install-AlbionProfit.ps1`: helper that prompts for those two choices and runs the MSI silently.
- `Install-Npcap.ps1`: setup helper used by the MSI to install Npcap when missing, by downloading and verifying the official pinned signed installer; Npcap is never bundled.
- `AlbionProfit-win-x64.zip`: portable self-contained single-file build.

The app captures without admin when Npcap is installed with its default settings; all REST-driven features work with no admin and no Npcap. Live operation codes still need the in-game validation listed in Current status.

## Data notes

`data/ATTRIBUTION.md` lists dataset sources and licenses. The full JSON datasets are downloaded once on demand and are not committed; a small seed item list ships with the app so the first snapshot can run before the full catalogue is available. Runtime SQLite files live in the app's `cache/` and `store/` directories and are disposable (except that the store holds profiles, journal and settings).

## Data sources

- [Albion Online Data Project](https://www.albion-online-data.com/) for prices, history, charts and order books. Requests are batched, cached and rate-limited.
- [ao-bin-dumps](https://github.com/ao-data/ao-bin-dumps) for item names and world data. No item endpoint exists in AODP.
- [Albion Journal](https://github.com/VAnatoliyV/albion-craft-profit) (MIT) for craft formula references and dataset structure, with attribution and its MIT notice.
- [Statistics Analysis](https://github.com/Triky313/AlbionOnline-StatisticsAnalysis) (GPL-3.0) for crafting and trade math, the live capture stack and window design. Source is ported under the same GPL-3.0 license with attribution and preserved notices.

AODP prices are aggregated orders and can be stale or manipulated. The app shows order age and filters by volume; a live feed is optional and only sees markets the character browses.

## Market data pipeline

`SnapshotService` owns the rhythm: a full baseline of every marketable item across the eight European locations twice a day (06:00 and 18:00 UTC), a hot-set refresh every five minutes for profile-relevant items, the watchlist and open views, and coalesced on-demand reads. `AodpClient` handles batching, compression, rate limits and retries; `ItemCatalog` supplies the marketable universe, item values and recipes.

Quotes are stored in SQLite with a separate freshness index. A live observation marks its item/location/quality key fresh and the REST layer skips that key until the window expires. The ported Photon capture feeds the same `ObserveLiveOrderAsync` seam. It also uploads captured market prices and orders to AODP while the `UploadToAodp` setting is on, which is the default. The upload payload carries no character, wallet, storage, loot, journal or session data.

## Flip math

A flip buys at a city's lowest standing sell order and exits either by filling a buy order (sales tax only: 8%, or 4% with premium) or by posting a sell order (sales tax plus a 2.5% setup fee). Results show net profit, ROI and silver/hour from a configurable round-trip time. Filters use 7-day volume, order age (2 h maximum by default), the active character's tier/enchant caps and a troll-order cutoff at a configurable multiple of the 7-day median. Black Market instant flips fall back to the orderbook endpoint when the snapshot is old.

## Craft math

`CraftingCalculator` resolves the full recipe tree, prices materials from the snapshot (refundable refined resources are multiplied by `1 - RRR`), and applies the production bonus `PB = 18 (or hideout) + daily + 59 focus + 15 specialty (40 refining)`, `RRR = PB / (100 + PB)`. Station fee is `item value × 0.1125 × fee-per-100-nutrition / 100 × batch`, rounded up once per order; focus cost halves every 10,000 efficiency points; journal profit comes from fame divided by journal capacity and the empty/full journal spread. `RefiningCalculator` uses the same engine with the refining specialty. `CookingCalculator` divides batch cost and nutrition per unit; `EnchantCalculator` prices rune/soul/relic steps and the @0→@3 chain; `LaborerCalculator` turns resources and fame per resource into filled journals and profit per labourer and house. Crafting, Refining, Cooking/Alchemy, Enchanting and Laborers views show the recipe or cost breakdown, margins against Black Market and city sell, and the cheapest city.

## Price cleaning and quality value

All price reads now pass through `PriceCleaner` at the SQLite boundary, so no view or calculator sees a raw ask. The snapshot pipeline stores a monthly normal per item and quality. It takes the daily city averages, then the median across cities per day, then the median of the last 30 daily medians, with a minimum of 3 days. `QualityValue` applies the 0.689/0.25/0.05/0.01/0.001 distribution with spec-point rolls and nearest-lower fallback. `StabilityReplay` shows how often today's trade worked over recent days. `BestChannel` picks Black Market versus the best city automatically. The Flipper detail shows the stability hit rate.

## Price and doability filters

`PriceCleaner` computes one monthly normal price per item and quality from city medians, then material medians, then the BM median, then current asks. It caps asks at 1.4× normal, flags sub-0.5× prices and ignores orders older than 24 h (72 h for artifacts; BM history is not age-checked). Manual overrides win. Capture silver events update the active wallet and the Journal.

Per character, the filter panel enables each doability criterion separately (affordability, craft/refine mastery, materials vs money, carry weight, island size, labourer slots) with a master switch; hidden rows keep their reason and can be revealed again in the Optimizer. The daily bonus defaults to 0. A featured item's 10% or 20% is an explicit per-character override, reset at 10:00 UTC, added to the production bonus before RRR. Premium defaults off per character: 4% tax with premium, 8% otherwise, 2.5% setup fee only on posted orders.

## Game lifecycle (opt-in)

Settings offers three off-by-default options: start AlbionProfit with Albion (process `Albion-Online`), close it when Albion closes (only available with the first), and start at Windows login via an HKCU Run key (no admin). The watcher starts capture and shows the window on game start; on game exit it stops capture, checkpoints every SQLite database, closes the active journal session and, if opted in, shows a short cancellable countdown before shutdown. A tray icon supports minimized startup without desktop notifications.

## Optimizer and Dashboard

Every module emits one `Opportunity` shape (module, kind, item, target, expected profit, ROI, silver/hour, risk, effort, data age and confidence). `OptimizerService` normalizes each metric to [0,1], applies configurable weights (risk and effort are penalties), discounts stale or low-confidence data and enforces the active character's tier/enchant caps. Weights and named presets persist per account and character. The Dashboard shows the ranked "best opportunity now" list with a reason per row plus snapshot age and capture state; the Optimizer view edits weights live.

## Island and transport

`IslandCalculator` covers v1 plots and pastures: seeds/animals, watering focus, growth cycles, spec-based yield bonus and market prices per city, projected per cycle, per day and for the whole island. `TransportCalculator` caps a haul by carry weight and budget, nets sales tax and the setup fee for posted orders, and reports profit per trip, silver/hour and a risk weight for the future optimizer. Both views are profile-aware and sortable.

## Capture foundation

The Photon package parser and Protocol18 libraries are ported from Statistics Analysis (GPL-3.0). Parsed packets become domain events on an in-process bus: character detection drives `CharacterSessionTracker`, and market orders feed the live freshness index and the Sniper view. Npcap and raw-socket provider selection, start/stop and header status events are in place; capture backends are injected so everything is testable headless.

Still needs verification with the game running: the live market-order operation code and parameter layout (the decoder currently uses a documented synthetic layout), the character event code and parameter positions, and the Npcap/raw-socket backends themselves (the injected backends are not yet ported from SA's `LibpcapPacketProvider` and `SocketsPacketProvider`). Encrypted packets are skipped by the ported parser, as in the original.

## Characters and sessions

Account-wide settings (server, premium, default tax) are stored once. Each character keeps its own specs, focus pool, city, caps, budget, carry weight, island size, labourers and learned preferences. The header switcher selects the active character; `CharacterSessionTracker` closes the previous session, opens a new one, refreshes the hot set and stamps later capture events. A detected in-game switch wins over a manual selection. The official gameinfo API can resolve a character id.

## Storage and gathering history

Storage container join/leave and item add/remove payloads (adapted from Statistics Analysis's `AttachItemContainerEvent`, `InventoryPutItemEvent` and `InventoryDeleteItemEvent`, GPL-3.0) become `StorageChange` records with running balances; they update materials on hand for the doability filter. Harvest payloads (adapted from `HarvestFinishedEvent`/`NewSimpleItemEvent`) become `GatheringRecord` entries valued at cleaned AODP prices and fed to the Journal. Both are stamped with the active character and session. Storage History filters by container/city/item and exports CSV; Gathering shows session/period and per-resource totals. Item id, quantity and city/zone are extension keys in synthetic payloads, pending live packet validation.

## Capture event handlers

Trade/mail payloads (sales, purchases, mails) and loot events are parsed from synthetic packet shapes adapted from Statistics Analysis's mail and `GrabbedLootEvent` handling (GPL-3.0), with ao-loot-logger style looter/victim guild, alliance and name fields plus 120-second dedup. `TradeEvent` and `LootEvent` records are stored in SQLite, valued from AODP prices, stamped with the active character and session, and fed into the Journal automatically. Trade Monitor shows per-session/period trades, per-item ranking and profit by hour; Loot Log filters by tier, shows per-player totals and exports CSV. Operation codes for live packets are configurable and still need in-game validation.

## Deal scanner and alerts

Per-character watchlist rules (item, quality, city, max buy, min margin) are editable from a Watchlist panel and the Flipper/Black Market views. `DealScanner` runs on a configurable interval, evaluates the hot set and watchlist through the shared rules with doability applied, and raises in-app alerts when profit/ROI and module thresholds are met. Alerts appear in a header badge and an Alert Center panel with dismiss, snooze and jump-to-item; duplicates are suppressed until a deal changes materially. Settings persist the interval, thresholds and module toggles per account.

## Journal data

`JournalService` records trade/craft/refine/island/loot/manual entries with character, session, timestamp, item, quantity, realized silver and projected silver. The Journal view switches between session/month/year/all-time and between one character and all characters, shows realized/projected KPIs and best item, supports manual add/edit/delete, and exports/imports the filtered CSV. Wallet changes from capture and "mark taken/placed" actions from the calculator views already feed it; automatic trade/loot capture feeds plug into `IJournalFeed`. Per-character and combined period totals are kept in indexed buckets, so the switcher neither mixes characters nor needs a full scan.

## License

GPL-3.0. See [LICENSE](LICENSE). Third-party datasets keep their own licenses and attribution.
