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
    /// Reads the oldest timestamp from each retention-managed store with one MIN query
    /// per store, without materialising any row. Null entries are empty stores.
    /// </summary>
    private async Task<(DateTimeOffset? Events, DateTimeOffset? History, DateTimeOffset? Journal)>
        OldestTimestampsAsync(CancellationToken cancellationToken)
    {
        var events = await _events.OldestTimestampAsync(cancellationToken).ConfigureAwait(false);
        var history = await _history.OldestTimestampAsync(cancellationToken).ConfigureAwait(false);
        var journal = await _journal.OldestTimestampAsync(cancellationToken).ConfigureAwait(false);
        return (events, history, journal);
    }

    /// <summary>
    /// Read-only check for upgrade safety: true when any retention-managed store still
    /// holds a row older than the cutoff. Driven by the per-store MIN timestamps, so it
    /// never materialises a store's rows just to inspect the oldest one. Nothing is
    /// deleted here; the caller decides the default.
    /// </summary>
    public async Task<bool> HasDataOlderThanAsync(DateTimeOffset cutoff,
        CancellationToken cancellationToken = default)
    {
        var (events, history, journal) = await OldestTimestampsAsync(cancellationToken).ConfigureAwait(false);
        return IsOlder(events, cutoff) || IsOlder(history, cutoff) || IsOlder(journal, cutoff);
    }

    private static bool IsOlder(DateTimeOffset? oldest, DateTimeOffset cutoff) =>
        oldest.HasValue && oldest.Value < cutoff;

    /// <summary>
    /// True when any retention-managed store holds at least one row, regardless of its
    /// age. Used by the first-creation guard: any pre-existing data means a legacy
    /// upgrade, not a fresh install.
    /// </summary>
    public async Task<bool> HasAnyDataAsync(CancellationToken cancellationToken = default)
    {
        var (events, history, journal) = await OldestTimestampsAsync(cancellationToken).ConfigureAwait(false);
        return events.HasValue || history.HasValue || journal.HasValue;
    }

    /// <summary>
    /// First-creation upgrade guard. When retention.db was just created on a store that
    /// already holds any data, KeepForever is turned on and persisted before any prune
    /// runs. Age is deliberately ignored: a store whose rows are all younger than the
    /// default window would otherwise be silently pruned once they cross it, with no
    /// opt-in from the user. A genuinely empty install keeps the normal 365-day,
    /// retention-on default. Returns the settings now in force.
    /// </summary>
    public async Task<RetentionSettings> ApplyFirstCreationSafetyAsync(
        bool wasCreatedNow, IRetentionSettingsStore store, RetentionSettings current,
        DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (!wasCreatedNow) return current;
        var safe = new RetentionSettings { Days = current.Days, KeepForever = true };
        try
        {
            // Any non-empty store is legacy. Comparing against 'now' is unnecessary and
            // unsafe: recent rows would be left on a retention-ON default and pruned
            // later without an explicit opt-in.
            if (!await HasAnyDataAsync(cancellationToken).ConfigureAwait(false)) return current;

            await store.SaveAsync(safe, cancellationToken).ConfigureAwait(false);
            CaptureLog.WriteWarn(typeof(RetentionService),
                "retention.db was created on a store that already holds trades, loot, storage or "
                + "journal history; KeepForever was set so none of it is deleted until retention "
                + "is enabled explicitly.");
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
            // Persist best-effort so the next launch does not fall back to the 365-day
            // retention default and prune the very history we just decided to protect.
            // A failed save must not undo this run's in-memory safety or crash startup.
            try
            {
                await store.SaveAsync(safe, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception saveException)
            {
                CaptureLog.WriteWarn(typeof(RetentionService),
                    $"Could not persist KeepForever after the failed legacy check ({saveException.Message}); "
                    + "history stays protected for this run.");
            }
            return safe;
        }
    }
}
