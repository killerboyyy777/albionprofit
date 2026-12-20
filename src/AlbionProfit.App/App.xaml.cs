using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using AlbionProfit.App.Services;
using AlbionProfit.App.Views;

namespace AlbionProfit.App;

public partial class App : Application
{
    private TrayService? _tray;
    private bool _cleanupStarted;
    private EventWaitHandle? _restoreSignal;
    private Task? _restoreListener;

    // Held for the lifetime of the process. The SID makes it global across console
    // and RDP sessions for the same user without needing a custom ACL.
    private static Mutex? _singleInstanceMutex;
    private static string InstanceName => "AlbionProfit_" + (WindowsIdentity.GetCurrent().User?.Value ?? "default");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _singleInstanceMutex = new Mutex(true, @"Global\" + InstanceName, out var createdNew);
        if (!createdNew)
        {
            // Wake the running instance so a --minimized second launch is reachable.
            try
            {
                using var signal = EventWaitHandle.OpenExisting(@"Global\Restore_" + InstanceName);
                signal.Set();
            }
            catch (Exception) { /* the first instance may not be listening yet */ }
            Shutdown(0);
            return;
        }

        _restoreSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Global\Restore_" + InstanceName);
        _restoreListener = Task.Run(() =>
        {
            while (_restoreSignal.WaitOne())
                Dispatcher.Invoke(() => RestoreWindow());
        });

        try
        {
            await AppServices.InitializeAsync().ConfigureAwait(true);
            var window = new MainWindow();
            MainWindow = window;
            window.Closing += Window_Closing;
            var minimized = e.Args.Any(argument => argument == "--minimized");
            if (minimized)
                _tray = new TrayService(() => Dispatcher.Invoke(RestoreWindow), RequestExit);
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

    private void RestoreWindow()
    {
        if (MainWindow is not { } window) return;
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_cleanupStarted) return;
        e.Cancel = true;
        _ = ExitAsync();
    }

    private void RequestExit() => _ = ExitAsync();

    private async Task ExitAsync()
    {
        if (_cleanupStarted) return;
        _cleanupStarted = true;
        AppServices.RequestShutdown();
        try
        {
            AppServices.Capture?.Stop();
            AppServices.Capture?.Dispose();
            if (AppServices.CaptureBus is { } bus)
            {
                try { await bus.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(true); }
                catch (TimeoutException) { /* a slow handler must not hang shutdown */ }
            }
            await AppServices.StopBackgroundServicesAsync().ConfigureAwait(true);
            if (AppServices.Sessions is { } sessions)
                await sessions.CloseActiveSessionAsync().ConfigureAwait(true);
            await AppServices.FlushAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            // A failed background stop must not prevent the checkpoint attempt.
            try { await AppServices.FlushAsync().ConfigureAwait(false); }
            catch (Exception) { /* best effort at exit */ }
        }
        Dispatcher.Invoke(Shutdown);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Never block the dispatcher here: an in-flight switch holds the session
        // gate while its UI continuation waits for this thread. Cleanup is awaited
        // before Shutdown in ExitAsync, so OnExit only does best-effort fallback.
        AppServices.RequestShutdown();
        if (!_cleanupStarted) _ = ExitAsync();
        _tray?.Dispose();
        _restoreSignal?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
