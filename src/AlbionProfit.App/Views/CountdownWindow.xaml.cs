using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace AlbionProfit.App.Views;

/// <summary>Short visible countdown before the opt-in close-with-game shutdown.</summary>
public sealed partial class CountdownWindow : Window
{
    private readonly int _seconds;
    private readonly Action _onComplete;
    private readonly DispatcherTimer _timer;
    private readonly DateTime _started = DateTime.UtcNow;
    private bool _completed;

    public CountdownWindow(int seconds, Action onComplete)
    {
        InitializeComponent();
        _seconds = Math.Max(1, seconds);
        _onComplete = onComplete ?? throw new ArgumentNullException(nameof(onComplete));
        UpdateMessage(_seconds);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += Timer_Tick;
        Closed += CountdownWindow_Closed;
        // In --minimized/tray mode the main window was never shown, and WPF cannot
        // own a window that has not been loaded.
        var owner = Application.Current?.MainWindow;
        if (owner is { IsLoaded: true }) Owner = owner;
        Topmost = true;
        _timer.Start();
    }

    public static CountdownWindow Show(int seconds, Action onComplete)
    {
        var window = new CountdownWindow(seconds, onComplete);
        window.Show();
        return window;
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        var remaining = _seconds - (int)(DateTime.UtcNow - _started).TotalSeconds;
        if (remaining <= 0)
        {
            _timer.Stop();
            Complete();
            Close();
            return;
        }
        UpdateMessage(remaining);
    }

    private void Complete()
    {
        if (_completed) return;
        _completed = true;
        try
        {
            _onComplete();
        }
        catch (Exception exception)
        {
            // A failed shutdown callback must never fault the dispatcher or strand the window.
            Debug.WriteLine($"Close-with-game callback failed: {exception}");
        }
    }

    private void CountdownWindow_Closed(object? sender, EventArgs e)
    {
        _timer.Stop();
        _timer.Tick -= Timer_Tick;
        Closed -= CountdownWindow_Closed;
    }

    private void UpdateMessage(int remaining) =>
        Message.Text = $"Albion Online closed. Closing AlbionProfit in {remaining} s.";

    /// <summary>Cancels the countdown without running the shutdown callback.</summary>
    public void Cancel()
    {
        _timer.Stop();
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Cancel();

    /// <summary>
    /// IsCancel only routes Esc through Window.DialogCancelCommand, which is registered by
    /// ShowDialog(). The countdown is opened with Show(), so handle Esc directly here.
    /// Cancel() (not Complete()) stops the timer, so the shutdown callback never runs.
    /// </summary>
    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Cancel();
        e.Handled = true;
    }
}
