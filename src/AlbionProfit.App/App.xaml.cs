using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Services;
using AlbionProfit.App.Views;

namespace AlbionProfit.App;

public partial class App : Application
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string? commandLine, int flags);

    private TrayService? _tray;
    private Window? _startupWindow;
    private bool _cleanupStarted;
    private EventWaitHandle? _restoreSignal;
    private Task? _restoreListener;
    private readonly CancellationTokenSource _restoreStop = new();

    // Held for the lifetime of the process. The SID makes it global across console
    // and RDP sessions for the same user without needing a custom ACL.
    private static Mutex? _singleInstanceMutex;
    private static string InstanceName => "AlbionProfit_" + (WindowsIdentity.GetCurrent().User?.Value ?? "default");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // A silent upgrade can close this instance; ask Windows to bring it back,
        // but not after crashes, hangs or reboots. RESTART_NO_PATCH is deliberately
        // NOT set: a silent upgrade should restore the app after the patch completes.
        RegisterApplicationRestart(null, 1 | 2 | 8);

        // Create the restore event BEFORE the mutex. Opening it after the mutex left a race
        // window: a second launch there failed OpenExisting, swallowed the exception and
        // vanished instead of waking the first instance. The event now exists before the
        // mutex decides ownership, so the loser can always signal the winner. AutoReset
        // keeps an early signal pending until the listener starts.
        _restoreSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Global\Restore_" + InstanceName);
        _singleInstanceMutex = new Mutex(true, @"Global\" + InstanceName, out var createdNew);
        if (!createdNew)
        {
            // Wake the running instance so a --minimized second launch is reachable. The
            // event was created above, so our handle targets it; a bounded OpenExisting
            // retry also covers a handle published late on the owner side.
            if (!TryWakeRunningInstance(@"Global\Restore_" + InstanceName))
            {
                try { _restoreSignal.Set(); }
                catch (Exception) { /* best effort; the first instance polls as a fallback */ }
            }
            Shutdown(0);
            return;
        }

        ShowStartupProgress();
        try
        {
            await AppServices.InitializeAsync().ConfigureAwait(true);
            var window = new MainWindow();
            MainWindow = window;
            window.Closing += Window_Closing;

            // Only start listening once a window exists, so an early restore signal
            // is not consumed and lost while startup is still loading datasets.
            _restoreListener = Task.Run(() =>
            {
                while (!_restoreStop.IsCancellationRequested)
                {
                    if (!_restoreSignal.WaitOne(TimeSpan.FromMilliseconds(500))) continue;
                    if (_restoreStop.IsCancellationRequested) break;
                    Dispatcher.Invoke(RestoreWindow);
                }
            });

            var minimized = e.Args.Any(argument => argument == "--minimized");
            if (minimized)
                _tray = new TrayService(() => Dispatcher.Invoke(RestoreWindow), RequestExit);
            else
                window.Show();
            _startupWindow?.Close();
            _startupWindow = null;

            AppServices.StartBackgroundServices();
        }
        catch (Exception exception)
        {
            _startupWindow?.Close();
            _startupWindow = null;
            CaptureLog.WriteError(typeof(App), exception);
            MessageBox.Show(AppServices.DescribeStartupFailure(exception),
                "AlbionProfit startup failed", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// Bounded wake of the running instance. Called by a losing second launch; retrying a few
    /// times with short waits avoids the old race where a single OpenExisting failure silently
    /// dropped the restore request.
    /// </summary>
    internal static bool TryWakeRunningInstance(string restoreEventName, int attempts = 3)
    {
        for (var attempt = 0; attempt < Math.Max(1, attempts); attempt++)
        {
            try
            {
                using var signal = EventWaitHandle.OpenExisting(restoreEventName);
                signal.Set();
                return true;
            }
            catch (WaitHandleCannotBeOpenedException) when (attempt < attempts - 1)
            {
                Thread.Sleep(20);
            }
            catch (Exception)
            {
                return false;
            }
        }
        return false;
    }

    private void ShowStartupProgress()
    {
        var text = new TextBlock
        {
            Text = "Starting AlbionProfit - loading market data...",
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE3, 0xE8, 0xED)),
            FontSize = 14,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
        _startupWindow = new Window
        {
            Title = "AlbionProfit",
            Width = 360,
            Height = 90,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1D, 0x23, 0x29)),
            Content = text
        };
        _startupWindow.Show();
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
        // Keep cancelling while cleanup is in flight. Otherwise a second close during
        // async cleanup slips through and Shutdown runs before the journal cancel, bus
        // drain, session close and checkpoint finish. ExitAsync's own Shutdown closes
        // the window once cleanup completes; never call Shutdown from the closing handler.
        if (_cleanupStarted) { e.Cancel = true; return; }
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
            // A running journal import writes rows in per-leg transactions; cancel and
            // await it before rollback/checkpoint so no half-imported group survives.
            if (AppServices.JournalViewModel is { } journal)
                await journal.CancelActiveOperationAsync().ConfigureAwait(true);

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
        _restoreStop.Cancel();
        _restoreSignal?.Set(); // wake WaitOne so the listener can observe cancellation
        try { _restoreListener?.Wait(TimeSpan.FromSeconds(2)); }
        catch (Exception) { /* shutdown must not hang on the listener */ }
        _restoreSignal?.Dispose();
        _tray?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
