using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;

namespace AlbionProfit.App.Services;

/// <summary>Applies age-based retention on startup and once a day.</summary>
public sealed class RetentionService
{
    /// <summary>The default age window used when retention settings are first created.</summary>
    public const int DefaultRetentionDays = 365;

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

    /// <summary>
    /// Read-only check for upgrade safety: true when any retention-managed store still
    /// holds a row older than the cutoff. Each query is ordered newest first, so the
    /// last row is the oldest. Nothing is deleted here; the caller decides the default.
    /// </summary>
    public async Task<bool> HasDataOlderThanAsync(DateTimeOffset cutoff,
        CancellationToken cancellationToken = default)
    {
        var trades = await _events.QueryTradesAsync(cancellationToken: cancellationToken, limit: 0)
            .ConfigureAwait(false);
        if (trades.Count > 0 && trades[^1].Timestamp < cutoff) return true;

        var loots = await _events.QueryLootsAsync(cancellationToken: cancellationToken, limit: 0)
            .ConfigureAwait(false);
        if (loots.Count > 0 && loots[^1].Timestamp < cutoff) return true;

        var storage = await _history.QueryStorageAsync(cancellationToken: cancellationToken, limit: 0)
            .ConfigureAwait(false);
        if (storage.Count > 0 && storage[^1].Timestamp < cutoff) return true;

        var gathering = await _history.QueryGatheringAsync(cancellationToken: cancellationToken, limit: 0)
            .ConfigureAwait(false);
        if (gathering.Count > 0 && gathering[^1].Timestamp < cutoff) return true;

        var journal = await _journal.QueryDetailedAsync(limit: 0, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return journal.Count > 0 && journal[^1].Timestamp < cutoff;
    }

    /// <summary>
    /// First-creation upgrade guard. When retention.db was just created on a store that
    /// already holds data older than the default window, KeepForever is turned on and
    /// persisted before any prune runs. A fresh install with no old data keeps the
    /// normal 365-day, retention-on default. Returns the settings now in force.
    /// </summary>
    public async Task<RetentionSettings> ApplyFirstCreationSafetyAsync(
        bool wasCreatedNow, IRetentionSettingsStore store, RetentionSettings current,
        DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (!wasCreatedNow) return current;
        var safe = new RetentionSettings { Days = current.Days, KeepForever = true };
        try
        {
            var cutoff = now - TimeSpan.FromDays(DefaultRetentionDays);
            if (!await HasDataOlderThanAsync(cutoff, cancellationToken).ConfigureAwait(false)) return current;

            await store.SaveAsync(safe, cancellationToken).ConfigureAwait(false);
            CaptureLog.WriteWarn(typeof(RetentionService),
                $"retention.db was created on a store with data older than {DefaultRetentionDays} days; "
                + "KeepForever was set so no trade, loot, storage or journal history is deleted "
                + "until retention is enabled explicitly.");
            return safe;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Fail safe: if the check cannot be completed, keep everything rather than
            // risk deleting history the user has not opted to prune.
            CaptureLog.WriteWarn(typeof(RetentionService),
                $"Could not verify legacy data before the first retention pass ({exception.Message}); "
                + "KeepForever was set until retention is enabled explicitly.");
            return safe;
        }
    }
}
