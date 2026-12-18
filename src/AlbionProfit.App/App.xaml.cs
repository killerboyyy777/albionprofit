using System.Windows;
using AlbionProfit.App.Services;
using AlbionProfit.App.Views;

namespace AlbionProfit.App;

public partial class App : Application
{
    private TrayService? _tray;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            await AppServices.InitializeAsync().ConfigureAwait(true);
            var window = new MainWindow();
            MainWindow = window;
            var minimized = e.Args.Any(argument => argument == "--minimized");
            if (minimized)
                _tray = new TrayService(
                    () => Dispatcher.Invoke(() =>
                    {
                        window.Show();
                        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                        window.Activate();
                    }),
                    () => Dispatcher.Invoke(Shutdown));
            else
                window.Show();

            AppServices.StartLifecycleWatcher();
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "AlbionProfit startup failed", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Synchronous checkpoint: the journal must never lose data during shutdown.
        AppServices.Sessions?.CloseActiveSessionAsync().GetAwaiter().GetResult();
        AppServices.FlushAsync().GetAwaiter().GetResult();
        _tray?.Dispose();
        AppServices.GameWatcher?.Dispose();
        AppServices.Scanner?.StopMonitoring();
        base.OnExit(e);
    }
}
