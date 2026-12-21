using AlbionProfit.App.ViewModels;
using AlbionProfit.App.Views;

namespace AlbionProfit.App.Services;

/// <summary>
/// One navigation module: ordered metadata plus the factories that build its view model
/// and its view. Neither factory runs while the catalog is read, so obtaining the module
/// list has no service-locator or UI side effects. The shell owns the resulting instances
/// and bypasses this catalog for everything except the initial ordered metadata.
/// </summary>
public sealed record ModuleDefinition(
    string Title,
    string Glyph,
    string Description,
    Func<object> ViewModelFactory,
    Func<object, object> ViewFactory);

/// <summary>
/// The shell's modules in display order. All 21 definitions are pure metadata: every
/// view model and view is created lazily, on first selection of its module.
/// </summary>
public static class ModuleCatalog
{
    public static IReadOnlyList<ModuleDefinition> GetModules() =>
    [
        new ModuleDefinition("Alerts", "⚑", "In-app deal alerts with dismiss, snooze and jump-to-item.",
            () => AppServices.AlertCenterViewModel, vm => new AlertCenterView { DataContext = vm }),
        new ModuleDefinition("Watchlist", "★", "Per-character item rules with price and margin thresholds.",
            () => AppServices.WatchlistViewModel, vm => new WatchlistView { DataContext = vm }),
        new ModuleDefinition("Dashboard", "▣", "Best opportunities now, snapshot age and capture state.",
            () => AppServices.DashboardViewModel, vm => new DashboardView { DataContext = vm }),
        new ModuleDefinition("Flipper", "⇄", "City-to-city and city-to-Black-Market arbitrage from the snapshot.",
            () => AppServices.FlipperViewModel, vm => new FlipperView { DataContext = vm }),
        new ModuleDefinition("Black Market", "₿", "Caerleon buy to Black Market instant sell, orderbook-backed when stale.",
            () => AppServices.BlackMarketViewModel, vm => new BlackMarketView { DataContext = vm }),
        new ModuleDefinition("Sniper", "◎", "Cheap live sell orders with Black Market resale margin.",
            () => AppServices.SniperViewModel, vm => new SniperView { DataContext = vm }),
        new ModuleDefinition("Crafting", "⚒", "Full recipe tree with station fee, return rate and focus.",
            () => AppServices.CraftingViewModel, vm => new CraftingView { DataContext = vm }),
        new ModuleDefinition("Refining", "◈", "Refining margins with the +40 refining specialization.",
            () => AppServices.RefiningViewModel, vm => new CraftingView { DataContext = vm }),
        new ModuleDefinition("Cooking", "⚗", "Batch meals and potions with nutrition and focus.",
            () => AppServices.CookingViewModel, vm => new CookingView { DataContext = vm }),
        new ModuleDefinition("Enchanting", "✦", "Rune, soul and relic upgrade steps with quality kept.",
            () => AppServices.EnchantingViewModel, vm => new EnchantingView { DataContext = vm }),
        new ModuleDefinition("Laborers", "▤", "Journal fill costs, fame per resource and labourer types.",
            () => AppServices.LaborersViewModel, vm => new LaborersView { DataContext = vm }),
        new ModuleDefinition("Island", "△", "Farming plots and pastures; processing buildings come later.",
            () => AppServices.IslandViewModel, vm => new IslandView { DataContext = vm }),
        new ModuleDefinition("Transport", "⛟", "Routes with carry weight, budget and tax.",
            () => AppServices.TransportViewModel, vm => new TransportView { DataContext = vm }),
        new ModuleDefinition("Optimizer", "∑", "Ranked opportunities with configurable weights and presets.",
            () => AppServices.OptimizerViewModel, vm => new OptimizerView { DataContext = vm }),
        new ModuleDefinition("Journal", "▦", "Session, month, year and all-time P&L per character or combined, with CSV export.",
            () => AppServices.JournalViewModel, vm => new JournalView { DataContext = vm }),
        new ModuleDefinition("Trades", "⇅", "Captured sales, purchases and mails with per-item and hourly ranking.",
            () => AppServices.TradeMonitorViewModel, vm => new TradeMonitorView { DataContext = vm }),
        new ModuleDefinition("Storage", "▥", "Container changes, running balances and materials on hand.",
            () => AppServices.StorageHistoryViewModel, vm => new StorageHistoryView { DataContext = vm }),
        new ModuleDefinition("Gathering", "⛏", "Gathered resources with per-resource totals and AODP valuation.",
            () => AppServices.GatheringViewModel, vm => new GatheringView { DataContext = vm }),
        new ModuleDefinition("Loot", "☠", "Loot events with 120 s dedup, valuation, player totals and CSV export.",
            () => AppServices.LootLogViewModel, vm => new LootLogView { DataContext = vm }),
        new ModuleDefinition("Profile", "☺", "Character settings and the hot-set source.",
            () => AppServices.ProfileViewModel, vm => new ProfileView { DataContext = vm }),
        new ModuleDefinition("Settings", "⚙", "Capture source selection and start/stop controls.",
            () => AppServices.SettingsViewModel, vm => new SettingsView { DataContext = vm })
    ];

    /// <summary>
    /// Turns definitions into navigation items without invoking either factory. Kept
    /// separate from <see cref="GetModules"/> so the pure mapping can be tested with
    /// counting factories instead of the real service-locator instances.
    /// </summary>
    internal static IReadOnlyList<ModuleItem> CreateItems(IEnumerable<ModuleDefinition> definitions) =>
        definitions.Select(definition => new ModuleItem(
            definition.Title,
            definition.Glyph,
            definition.Description,
            definition.ViewModelFactory,
            definition.ViewFactory)).ToArray();

    /// <summary>Builds the navigation from the catalog and selects its first module.</summary>
    public static void ApplyTo(MainWindowViewModel viewModel) => ApplyTo(viewModel, GetModules());

    /// <summary>Testable mapping: same selection semantics with injected definitions.</summary>
    internal static void ApplyTo(MainWindowViewModel viewModel, IReadOnlyList<ModuleDefinition> definitions)
    {
        foreach (var item in CreateItems(definitions)) viewModel.Modules.Add(item);
        // Selection activates only this one module; the other 20 stay unconstructed.
        viewModel.SelectedModule = viewModel.Modules[0];
    }
}
