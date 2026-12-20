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

    /// <summary>Upper bound for how long shutdown waits on an in-flight check.</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<bool> _isGameRunning;
    private readonly Func<LifecycleSettings> _settings;
    private readonly Action _onGameStarted;
    private readonly Func<Task> _onGameStopped;
    private readonly object _lifecycleGate = new();
    private Timer? _timer;
    private bool _wasRunning;
    private bool _initialized;
    private int _checking;
    private CancellationTokenSource? _tickCts;
    private Task? _runningTask;
    private bool _stopped;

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
        lock (_lifecycleGate)
        {
            _stopped = false;
            _tickCts?.Dispose();
            _tickCts = new CancellationTokenSource();
            _timer?.Dispose();
            var due = interval ?? DefaultPollInterval;
            _timer = new Timer(_ => Tick(), null, due, due);
        }
        // The first sample establishes the baseline without any show/activate action.
        Tick();
    }

    /// <summary>
    /// Timer entry point. The check runs under a wrapper that observes failures and a
    /// cancellation token so a faulted probe cannot escape the callback, and a stopped
    /// watcher cannot take a start/stop action.
    /// </summary>
    private void Tick()
    {
        CancellationToken token;
        lock (_lifecycleGate)
        {
            if (_stopped) return;
            token = _tickCts?.Token ?? CancellationToken.None;
            if (_runningTask is not null && !_runningTask.IsCompleted) return;
            _runningTask = RunTickAsync(token);
        }
    }

    private async Task RunTickAsync(CancellationToken token)
    {
        try
        {
            await CheckAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Expected during shutdown; nothing more to do.
        }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(GameLifecycleWatcher), exception);
        }
    }

    public void StopMonitoring()
    {
        CancellationTokenSource? cts;
        Task? running;
        lock (_lifecycleGate)
        {
            _stopped = true;
            _timer?.Dispose();
            _timer = null;
            cts = _tickCts;
            running = _runningTask;
            _tickCts = null;
            _runningTask = null;
        }
        cts?.Cancel();
        if (running is not null)
        {
            try
            {
                if (!running.Wait(StopTimeout))
                    CaptureLog.WriteWarn(typeof(GameLifecycleWatcher),
                        $"Check did not stop within {StopTimeout.TotalSeconds:0} s of shutdown.");
            }
            catch (Exception exception)
            {
                CaptureLog.WriteError(typeof(GameLifecycleWatcher), exception);
            }
        }
        if (running is null || running.IsCompleted) cts?.Dispose();
    }

    public void Check() => Tick();

    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _checking, 1) != 0) return;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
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

            cancellationToken.ThrowIfCancellationRequested();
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
                    if (settings.StartWithGame)
                        // Await the whole stop action: cancelling this wait would let
                        // StopMonitoring return while the stop/checkpoint still runs.
                        await _onGameStopped().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // shutdown owns cancellation; the tick wrapper observes it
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
