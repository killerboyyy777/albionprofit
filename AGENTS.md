# Agent guide

AlbionProfit is a local Windows market tool for Albion Online (Europe). See README.md for the goal, layout and build commands. Work in this repo as a .NET 8 / C# core plus a web UI.

## Product rules

- Europe is the default server; keep it configurable rather than hard-coded across modules.
- Alerts appear in the app only. No desktop notifications.
- No build/equipment stats or tips, no kill data.
- English UI in v1.
- Our code is GPL-3.0. Reuse MIT datasets with attribution and their notice. Porting GPL-3.0 source (Statistics Analysis) is allowed under the same license; preserve its notices and attribution.
- Keep machine-, harness- and environment-specific details out of committed files.

## Where things live

- `src/AlbionProfit.App/Data/` — AODP client, rate limiter, SQLite market cache.
- `src/AlbionProfit.App/Journal/` — journal store. Its schema is a durable contract.
- `src/AlbionProfit.Web/wwwroot/` — UI assets. Current GRAPHITE tokens are provisional; the shell phase replaces them with the Statistics Analysis dark blue-gray palette.
- `data/` — bundled datasets. `cache/` and `store/` are runtime state and gitignored.

## UI shell direction (next phase)

The host window is borderless with an HTML-drawn title bar: drag region, min/max/close wired to the host, double-click to maximize, and native resize plus Windows Aero Snap kept working through `WM_NCHITTEST` in the host. Layout mirrors Statistics Analysis: a ~90px status header (server, character, capture state, location, each with a status dot), a collapsible left navigation (icon + label tabs folding to icons), content area and footer. Palette: `#1D2329` background, `#181E24` and `#14191F` surfaces, `#323B44` borders, `#F3F6F8` text, `#3AA6E8` accent, with red/green/orange semantics.

## Journal invariant

Journal rows are write-once facts with an explicit UTC timestamp, session id and basis (`realized` or `projected`). Period totals for session, month, year and all-time are maintained in `journal_period_totals` and rebuilt from entries on demand. A new module records entries through `JournalStore`, never by writing SQLite directly. Any change to this schema must preserve the ability to aggregate by period without a migration.

## Verification

A task is done when both commands pass from the repository root:

```bash
dotnet build AlbionProfit.sln
dotnet test AlbionProfit.sln
```

New data-layer behaviour needs a unit test with an injected fake HTTP handler or fake clock. Tests must not hit AODP or require a live network connection.
