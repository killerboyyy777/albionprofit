using System.Windows;
using AlbionProfit.App.Services;
using AlbionProfit.App.Views;

namespace AlbionProfit.App;

public partial class App : Application
{
    private TrayService? _tray;

    // Held for the lifetime of the process. A second instance must never reach the
    // startup stale-session sweep, which would close this instance's live session.
    private static Mutex? _singleInstanceMutex;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Claim the guard before any store is opened or any session is closed.
        _singleInstanceMutex = new Mutex(true, @"Local\AlbionProfit_SingleInstance", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("AlbionProfit is already running.", "AlbionProfit",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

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
                // Queued handlers read Sessions.CurrentSessionId when they start. Drain
                // the bus before the session is closed, otherwise a handler that starts
                // after the close can stamp rows with session_id = ''.
                try
                {
                    await AppServices.CaptureBus.DisposeAsync().AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // A slow handler must not block shutdown indefinitely.
                }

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
