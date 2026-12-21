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

    private static void AddModules(MainWindowViewModel viewModel) => ModuleCatalog.ApplyTo(viewModel);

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
