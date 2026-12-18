using System.Windows;
using System.Windows.Threading;

namespace AlbionProfit.App.Views;

/// <summary>Short visible countdown before the opt-in close-with-game shutdown.</summary>
public sealed partial class CountdownWindow : Window
{
    private readonly int _seconds;
    private readonly Action _onComplete;
    private readonly DispatcherTimer _timer;

    public CountdownWindow(int seconds, Action onComplete)
    {
        InitializeComponent();
        _seconds = Math.Max(1, seconds);
        _onComplete = onComplete;
        UpdateMessage(_seconds);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += Timer_Tick;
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
            _onComplete();
            Close();
            return;
        }
        UpdateMessage(remaining);
    }

    private readonly DateTime _started = DateTime.UtcNow;

    private void UpdateMessage(int remaining) =>
        Message.Text = $"Albion Online closed. Closing AlbionProfit in {remaining} s.";

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        Close();
    }
}
