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

    /// <summary>
    /// One icon family for the shell: Segoe MDL2 Assets private-use glyphs. Keyed by the
    /// module title so the same character is reused by the navigation tab and any other
    /// place that points at the module. No per-view icon fonts and no fallback "?".
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ModuleGlyphs = new Dictionary<string, string>
    {
        ["Alerts"] = "\uEB50",        // reminder bell
        ["Watchlist"] = "\uE734",     // star
        ["Dashboard"] = "\uE80F",     // home
        ["Flipper"] = "\uE8AB",       // switch
        ["Black Market"] = "\uE719",  // shop
        ["Sniper"] = "\uE721",        // search
        ["Crafting"] = "\uE90F",      // repair
        ["Refining"] = "\uE71C",      // filter
        ["Cooking"] = "\uE8EF",       // calculator
        ["Enchanting"] = "\uE945",    // lightning
        ["Laborers"] = "\uE716",      // people
        ["Island"] = "\uE8BE",        // leaf
        ["Transport"] = "\uE804",     // car
        ["Optimizer"] = "\uE9D2",     // area chart
        ["Journal"] = "\uE8A5",       // document
        ["Trades"] = "\uE71B",        // link
        ["Storage"] = "\uE8B7",       // folder
        ["Gathering"] = "\uE8B5",     // import
        ["Loot"] = "\uF133",          // open gift box
        ["Profile"] = "\uE77B",       // contact
        ["Settings"] = "\uE713"       // gear
    };

    public MainWindow()
    {
        InitializeComponent();

        _chrome = new WindowChromeController(this, MaximizedButton, ResizeMode.CanResize);
        // App cancels Closing while async shutdown cleanup runs. Dispose the chrome on
        // Closed instead, so the still-visible window keeps drag/maximize/resize hooks
        // until it actually closes (when ExitAsync's Shutdown gets there).
        Closed += MainWindow_Closed;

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
        // Render the shell first; populate the navigation at background priority. The
        // catalog only creates metadata now — a module's view model and view are built
        // on first selection, so this step can no longer keep the window off screen.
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

    /// <summary>
    /// Builds the ordered shell navigation with one shared glyph family. Factories come
    /// from the catalog and stay lazy; only the title-to-glyph mapping lives in the shell.
    /// </summary>
    private static void AddModules(MainWindowViewModel viewModel)
    {
        foreach (var definition in ModuleCatalog.GetModules())
        {
            var glyph = ModuleGlyphs.TryGetValue(definition.Title, out var mapped)
                ? mapped
                : definition.Glyph;
            viewModel.Modules.Add(new ModuleItem(
                definition.Title,
                glyph,
                definition.Description,
                definition.ViewModelFactory,
                definition.ViewFactory));
        }
        viewModel.SelectedModule = viewModel.Modules[0];
    }

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        _chrome.HandleHeaderMouseDown(e);

    private void Header_MouseMove(object sender, System.Windows.Input.MouseEventArgs e) =>
        _chrome.ContinueHeaderDrag(e);

    private void Header_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        _chrome.EndHeaderDrag();

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) => _chrome.ToggleMaximize();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void MainWindow_Closed(object? sender, EventArgs e) => _chrome.Dispose();
}
