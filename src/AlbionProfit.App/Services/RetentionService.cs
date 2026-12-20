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
    private Timer? _timer;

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
        _ = ApplyAsync();
        _timer = new Timer(_ => _ = ApplyAsync(), null, TimeSpan.FromHours(24), TimeSpan.FromHours(24));
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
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
        catch (Exception exception)
        {
            CaptureLog.WriteWarn(typeof(RetentionService), $"Retention pass failed: {exception.Message}");
        }
    }
}
