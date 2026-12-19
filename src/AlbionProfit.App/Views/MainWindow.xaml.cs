using System.Windows;
using System.Windows.Threading;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

namespace AlbionProfit.App.Views;

/// <summary>
/// Shell adapted from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis),
/// GPL-3.0. Wiring is local: the service locator replaces SA's view-model/service graph.
/// </summary>
public partial class MainWindow : Window
{
    private readonly WindowChromeController _chrome;

    public MainWindow()
    {
        InitializeComponent();

        _chrome = new WindowChromeController(this, MaximizedButton, ResizeMode.CanResize);
        Closing += MainWindow_Closing;

        var viewModel = new MainWindowViewModel
        {
            ServerStatusText = AppServices.Account.Server,
            CaptureStatusText = AppServices.Sessions.IsCaptureActive
                ? "Capture connected"
                : "Capture offline (Photon port pending)",
            CharacterStatusText = string.IsNullOrWhiteSpace(AppServices.Sessions.CurrentCharacter)
                ? "No character set"
                : AppServices.Sessions.CurrentCharacter,
            IsCharacterDetected = !string.IsNullOrWhiteSpace(AppServices.Sessions.CurrentCharacter),
            LocationStatusText = "Location unknown"
        };

        DataContext = viewModel;
        // Render the shell first; build the module views at background priority so a
        // slow view cannot keep the window off screen.
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (DataContext is MainWindowViewModel viewModel) AddModules(viewModel);
        }), DispatcherPriority.Background);
    }

    private static void AddModules(MainWindowViewModel viewModel)
    {
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Alerts", Glyph = "⚑",
            Description = "In-app deal alerts with dismiss, snooze and jump-to-item.",
            View = new AlertCenterView { DataContext = AppServices.AlertCenterViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Watchlist", Glyph = "★",
            Description = "Per-character item rules with price and margin thresholds.",
            View = new WatchlistView { DataContext = AppServices.WatchlistViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Dashboard", Glyph = "▣",
            Description = "Best opportunities now, snapshot age and capture state.",
            View = new DashboardView { DataContext = AppServices.DashboardViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Flipper",
            Glyph = "⇄",
            Description = "City-to-city and city-to-Black-Market arbitrage from the snapshot.",
            View = new FlipperView { DataContext = AppServices.FlipperViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Black Market",
            Glyph = "₿",
            Description = "Caerleon buy to Black Market instant sell, orderbook-backed when stale.",
            View = new BlackMarketView { DataContext = AppServices.BlackMarketViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Sniper",
            Glyph = "◎",
            Description = "Cheap live sell orders with Black Market resale margin.",
            View = new SniperView { DataContext = AppServices.SniperViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Crafting",
            Glyph = "⚒",
            Description = "Full recipe tree with station fee, return rate and focus.",
            View = new CraftingView { DataContext = AppServices.CraftingViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Refining",
            Glyph = "◈",
            Description = "Refining margins with the +40 refining specialization.",
            View = new CraftingView { DataContext = AppServices.RefiningViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Cooking / Alchemy", Glyph = "⚗",
            Description = "Batch meals and potions with nutrition and focus.",
            View = new CookingView { DataContext = AppServices.CookingViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Enchanting", Glyph = "✦",
            Description = "Rune, soul and relic upgrade steps with quality kept.",
            View = new EnchantingView { DataContext = AppServices.EnchantingViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Laborers / Journals", Glyph = "▤",
            Description = "Journal fill costs, fame per resource and labourer types.",
            View = new LaborersView { DataContext = AppServices.LaborersViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Island", Glyph = "△",
            Description = "Farming plots and pastures; processing buildings come later.",
            View = new IslandView { DataContext = AppServices.IslandViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Transport", Glyph = "⛟",
            Description = "Routes with carry weight, budget and tax.",
            View = new TransportView { DataContext = AppServices.TransportViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Optimizer", Glyph = "∑",
            Description = "Ranked opportunities with configurable weights and presets.",
            View = new OptimizerView { DataContext = AppServices.OptimizerViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Journal", Glyph = "▦",
            Description = "Session, month, year and all-time P&L per character or combined, with CSV export.",
            View = new JournalView { DataContext = AppServices.JournalViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Trade Monitor", Glyph = "⇅",
            Description = "Captured sales, purchases and mails with per-item and hourly ranking.",
            View = new TradeMonitorView { DataContext = AppServices.TradeMonitorViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Storage History", Glyph = "▥",
            Description = "Container changes, running balances and materials on hand.",
            View = new StorageHistoryView { DataContext = AppServices.StorageHistoryViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Gathering", Glyph = "⛏",
            Description = "Gathered resources with per-resource totals and AODP valuation.",
            View = new GatheringView { DataContext = AppServices.GatheringViewModel }
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Loot Log", Glyph = "☠",
            Description = "Loot events with 120 s dedup, valuation, player totals and CSV export.",
            View = new LootLogView { DataContext = AppServices.LootLogViewModel }
        });

        var profileView = new ProfileView { DataContext = AppServices.ProfileViewModel };
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Profile",
            Glyph = "☺",
            Description = "Character settings and the hot-set source.",
            View = profileView
        });
        viewModel.Modules.Add(new ModuleItem
        {
            Title = "Settings",
            Glyph = "⚙",
            Description = "Capture source selection and start/stop controls.",
            View = new SettingsView { DataContext = AppServices.SettingsViewModel }
        });

        viewModel.SelectedModule = viewModel.Modules[0];
    }

    private static void Add(MainWindowViewModel viewModel, string title, string glyph, string description) =>
        viewModel.Modules.Add(new ModuleItem
        {
            Title = title,
            Glyph = glyph,
            Description = description,
            View = new PlaceholderView { Title = title, Description = description }
        });

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        _chrome.HandleHeaderMouseDown(e);

    private void Header_MouseMove(object sender, System.Windows.Input.MouseEventArgs e) =>
        _chrome.ContinueHeaderDrag(e);

    private void Header_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        _chrome.EndHeaderDrag();

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) => _chrome.ToggleMaximize();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e) => _chrome.Dispose();
}
