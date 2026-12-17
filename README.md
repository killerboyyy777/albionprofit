# AlbionProfit

A local Windows tool that answers one question for a single Albion Online character on the Europe server: **what is the most profitable thing I can do right now?** It combines daily AODP market snapshots with an optional live feed from `albiondata-client`, and reproduces the useful parts of paid market tools for free.

## Scope

- Europe server by default; the server stays a configuration value.
- One local app: a C# core in a WebView2 window, with a web UI (HTML/CSS/JavaScript).
- All processing is local. Alerts are in-app only.
- Live market data starts with albiondata-client; a later phase ports a Photon packet-capture stack that replaces it and does not upload to AODP.
- Out of scope for now: build/equipment stats and tips, kill data, other servers, desktop toast notifications.

## Current status

The scaffold and the AODP data layer are in place. The market modules, calculators, host window and UI views are being built incrementally; see the tab list below for the intended shape.

Planned tabs: Flipper, Sniper, Black Market instant flips, Deal scanner, Crafting, Refining, Cooking/alchemy, Enchanting, Laborers/journals, Island (farming and pastures first), Transport, Optimizer, Journal, Profile.

Later phases also add ported trade monitoring, item search, storage and gathering history, loot logging (with a 120-second dedup window and player reconciliation), and Journal views for session, month, year and all-time. The UI shell follows the Statistics Analysis window layout: a borderless custom window with an HTML-drawn title bar, a status header, a collapsible left navigation, content area and footer, in its dark blue-gray palette.

## Layout

```
src/AlbionProfit.App     C# host and core (data, profile, calculators, scanner, journal)
src/AlbionProfit.Web     web UI assets (HTML/CSS/JS, GRAPHITE design tokens)
data/                    bundled static datasets (items, recipes, world, craft meta)
tests/AlbionProfit.Tests xUnit tests
cache/                   disposable market snapshots (SQLite, gitignored)
store/                   durable user data: journal, profile (SQLite, gitignored)
```

## Build and test

Requires the .NET 8 SDK.

```bash
dotnet build AlbionProfit.sln
dotnet test AlbionProfit.sln
```

## Data sources

- [Albion Online Data Project](https://www.albion-online-data.com/) for prices, history, charts and order books. Requests are batched, cached and rate-limited.
- [ao-bin-dumps](https://github.com/ao-data/ao-bin-dumps) for item names and world data. No item endpoint exists in AODP.
- [Albion Journal](https://github.com/VAnatoliyV/albion-craft-profit) (MIT) for craft formula references and dataset structure, with attribution and its MIT notice.
- [Statistics Analysis](https://github.com/Triky313/AlbionOnline-StatisticsAnalysis) (GPL-3.0) for crafting and trade math, the live capture stack and window design. Source is ported under the same GPL-3.0 license with attribution and preserved notices.

AODP prices are aggregated orders and can be stale or manipulated. The app shows order age and filters by volume; a live feed is optional and only sees markets the character browses.

## Journal data

Every journal entry carries its own UTC timestamp and a run basis (realized or projected). profit equals revenue minus cost. Per-session, per-month, per-year and all-time totals are kept in indexed pre-aggregated buckets, so the period switcher does not need a schema change or a full scan.

## License

GPL-3.0. See [LICENSE](LICENSE). Third-party datasets keep their own licenses and attribution.
