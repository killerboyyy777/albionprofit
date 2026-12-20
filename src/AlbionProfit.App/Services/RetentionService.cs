using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;

namespace AlbionProfit.App.Services;

/// <summary>Applies age-based retention on startup and once a day.</summary>
public sealed class RetentionService
{
    private readonly EventStore _events;
    private readonly HistoryStore _history;
    private readonly JournalStore _journal;
    private readonly Func<RetentionSettings> _settings;
    private readonly object _sync = new();
    private readonly List<Task> _passes = [];
    private Timer? _timer;
    private CancellationTokenSource? _cts;

    public RetentionService(EventStore events, HistoryStore history, JournalStore journal,
        Func<RetentionSettings> settings)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public void Start()
    {
        _timer?.Dispose();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        QueuePass(token);
        _timer = new Timer(_ => QueuePass(token), null, TimeSpan.FromHours(24), TimeSpan.FromHours(24));
    }

    private void QueuePass(CancellationToken token)
    {
        lock (_sync)
        {
            _passes.RemoveAll(pass => pass.IsCompleted);
            // Start off the caller's thread: uncontended SQLite/gate awaits otherwise
            // complete synchronously on the UI thread during background startup.
            _passes.Add(Task.Run(() => ApplyAsync(token)));
        }
    }

    /// <summary>
    /// Stops new passes, cancels the ones in flight and waits for them with a bounded
    /// timeout. The timer alone used to leave a prune writing to stores being disposed.
    /// </summary>
    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        _cts?.Cancel();
        Task[] passes;
        lock (_sync)
        {
            passes = _passes.ToArray();
            _passes.Clear();
        }
        foreach (var pass in passes)
        {
            try { pass.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); }
            catch (Exception) { /* shutdown must not hang on a retention pass */ }
        }
        _cts?.Dispose();
        _cts = null;
    }

    public async Task ApplyAsync(CancellationToken cancellationToken = default)
    {
        var settings = _settings();
        if (settings.KeepForever) return;
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(Math.Max(1, settings.Days));
        try
        {
            await _events.PruneAsync(cutoff, cancellationToken).ConfigureAwait(false);
            await _history.PruneAsync(cutoff, cancellationToken).ConfigureAwait(false);
            await _journal.PruneSessionsWithEntriesAsync(cutoff, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stop() cancelled a pass; no warning needed during shutdown.
        }
        catch (Exception exception)
        {
            CaptureLog.WriteWarn(typeof(RetentionService), $"Retention pass failed: {exception.Message}");
        }
    }
}
