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

            AppServices.StartBackgroundServices();
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "AlbionProfit startup failed", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Run shutdown off the dispatcher: every await uses ConfigureAwait(false), so
        // the continuation never needs the blocked UI thread. Capture stops first.
        try
        {
            // Capture must stop before any checkpoint or dispose: a live backend can
            // otherwise raise events into stores that are already closing.
            AppServices.Capture?.Stop();
            AppServices.Capture?.Dispose();
            Task.Run(async () =>
            {
                await AppServices.StopBackgroundServicesAsync().ConfigureAwait(false);
                await AppServices.Sessions.CloseActiveSessionAsync().ConfigureAwait(false);
                await AppServices.FlushAsync().ConfigureAwait(false);
            }).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // A failed background stop must not prevent the checkpoint attempt below.
            try { AppServices.FlushAsync().ConfigureAwait(false).GetAwaiter().GetResult(); }
            catch (Exception) { /* best effort at exit */ }
        }

        _tray?.Dispose();
        base.OnExit(e);
    }
}
