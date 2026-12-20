using System.Diagnostics;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Profile;

namespace AlbionProfit.App.Services;

/// <summary>
/// Polls for the Albion process (SA confirms the name is "Albion-Online").
/// The process probe is injected so the whole lifecycle is testable headless.
/// </summary>
public sealed class GameLifecycleWatcher : IDisposable
{
    public const string ProcessName = "Albion-Online";

    private readonly Func<bool> _isGameRunning;
    private readonly Func<LifecycleSettings> _settings;
    private readonly Action _onGameStarted;
    private readonly Func<Task> _onGameStopped;
    private Timer? _timer;
    private bool _wasRunning;
    private bool _initialized;
    private int _checking;

    public GameLifecycleWatcher(
        Func<bool> isGameRunning,
        Func<LifecycleSettings> settings,
        Action onGameStarted,
        Func<Task> onGameStopped)
    {
        _isGameRunning = isGameRunning ?? throw new ArgumentNullException(nameof(isGameRunning));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _onGameStarted = onGameStarted ?? throw new ArgumentNullException(nameof(onGameStarted));
        _onGameStopped = onGameStopped ?? throw new ArgumentNullException(nameof(onGameStopped));
    }

    public event EventHandler? GameStarted;

    public event EventHandler? GameStopped;

    public bool IsGameRunning { get; private set; }

    /// <summary>Preferred poll interval: process enumeration is expensive, so 5 s is enough.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);

    public static bool DetectGameProcess() => Process.GetProcessesByName(ProcessName).Length > 0;

    public void StartMonitoring(TimeSpan? interval = null)
    {
        _ = CheckAsync();
        _timer?.Dispose();
        _timer = new Timer(_ => _ = CheckAsync(), null, interval ?? DefaultPollInterval,
            interval ?? DefaultPollInterval);
    }

    public void StopMonitoring()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public void Check() => _ = CheckAsync();

    public async Task CheckAsync()
    {
        if (Interlocked.Exchange(ref _checking, 1) != 0) return;
        try
        {
            var running = _isGameRunning();
            // The first sample establishes the baseline. A game that is already running
            // when the app starts is not a start transition, so no start action fires.
            if (!_initialized)
            {
                _initialized = true;
                _wasRunning = running;
                IsGameRunning = running;
                return;
            }
            if (running == _wasRunning) { IsGameRunning = running; return; }

            // Commit state before awaiting so a slow stop cannot fire twice.
            _wasRunning = running;
            IsGameRunning = running;
            var settings = _settings();
            try
            {
                if (running)
                {
                    GameStarted?.Invoke(this, EventArgs.Empty);
                    if (settings.StartWithGame) _onGameStarted();
                }
                else
                {
                    GameStopped?.Invoke(this, EventArgs.Empty);
                    if (settings.StartWithGame) await _onGameStopped().ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                CaptureLog.WriteError(typeof(GameLifecycleWatcher), exception);
            }
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    public void Dispose() => StopMonitoring();
}
