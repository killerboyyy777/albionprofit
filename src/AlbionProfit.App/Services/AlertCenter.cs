using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;

namespace AlbionProfit.App.Services;

public sealed class DealAlert
{
    public required string Id { get; init; }

    public required string Module { get; init; }

    public required string ItemId { get; init; }

    public required string Route { get; init; }

    /// <summary>Character that owned the opportunity; part of the dedup fingerprint.</summary>
    public string Character { get; init; } = "";

    public double Profit { get; set; }

    public double Roi { get; set; }

    public DateTimeOffset RaisedAt { get; set; }

    public string Fingerprint { get; set; } = "";

    public bool Dismissed { get; set; }

    public DateTimeOffset? SnoozedUntil { get; set; }

    /// <summary>
    /// Visibility last announced to Changed subscribers. Snooze/dismiss set it false;
    /// the dedup scan compares it with visibility now so an expired snooze fires Changed
    /// exactly once on the transition back to visible (never on every scan).
    /// </summary>
    public bool VisibleAtLastScan { get; set; } = true;
}

/// <summary>In-app alert list with deduplication, dismiss and snooze.</summary>
public sealed class AlertCenter : IDisposable
{
    private const int MaxAlerts = 100;
    private const int MaxSuppressed = 200;
    private static readonly TimeSpan SnoozePollInterval = TimeSpan.FromSeconds(1);

    // Self-contained expiry poll. It only runs while a non-dismissed alert still has a
    // future snooze, so an expired snooze refreshes subscribers without a fresh Raise.
    private Timer? _snoozeTimer;
    private bool _disposed;

    private readonly object _gate = new();
    private readonly List<DealAlert> _alerts = [];

    // Dismissed/snoozed deals are also tracked here, keyed by fingerprint. The
    // newest-only cap on _alerts can evict them, but the bounded set survives that
    // eviction so an old dismissed deal cannot re-raise as a brand new alert.
    private readonly LinkedList<DealAlert> _suppressed = new();
    private readonly Dictionary<string, LinkedListNode<DealAlert>> _suppressedByFingerprint =
        new(StringComparer.Ordinal);

    public event EventHandler? Changed;

    public IReadOnlyList<DealAlert> Snapshot()
    {
        lock (_gate) return _alerts.ToArray();
    }

    public int ActiveCount(DateTimeOffset now) => Visible(now).Count;

    public IReadOnlyList<DealAlert> Visible(DateTimeOffset now)
    {
        lock (_gate)
            return _alerts.Where(alert => !alert.Dismissed && (alert.SnoozedUntil is null || alert.SnoozedUntil <= now))
                .OrderByDescending(alert => alert.Profit).ToArray();
    }

    /// <summary>Raise an alert for the default (unattributed) character.</summary>
    public DealAlert Raise(Opportunity opportunity, DateTimeOffset now) => Raise(opportunity, now, "");

    /// <summary>
    /// Raise an alert for a specific character. The character is part of the dedup
    /// fingerprint, so one character's dismissal never suppresses another character's deal.
    /// </summary>
    public DealAlert Raise(Opportunity opportunity, DateTimeOffset now, string character)
    {
        character ??= "";
        // Include the buy city: two flips of one item to the same sell city from different
        // origins are different routes and must not be deduped into one alert.
        var fingerprint = $"{character}|{opportunity.Module}|{opportunity.ItemId}|{opportunity.Origin}|{opportunity.Target}";
        DealAlert result;
        var changed = false;
        lock (_gate)
        {
            // Include dismissed alerts: otherwise the next scan recreates a dismissed deal.
            // Look in the suppressed set too, because a dismissed/snoozed record may already
            // have been pushed out of the newest-only list.
            var existing = _alerts.FirstOrDefault(alert => alert.Fingerprint == fingerprint);
            if (existing is null
                && _suppressedByFingerprint.TryGetValue(fingerprint, out var suppressedNode))
                existing = suppressedNode.Value;

            var change = existing is null ? 1d
                : Math.Abs(existing.Profit - opportunity.ExpectedProfit) / Math.Max(1, Math.Abs(existing.Profit));
            if (existing is not null && change <= 0.05)
            {
                if (!existing.Dismissed) existing.Roi = opportunity.RoiPercent;
                result = existing; // deduplicated (and dismissal honoured) until profit moves materially

                // An expired snooze makes this alert visible again, but the dedup path
                // used to return quietly so no subscriber refreshed. Reuse the same
                // hidden->visible transition the expiry poll uses so the announcement
                // fires exactly once (outside the lock below).
                if (TransitionToVisible(existing, now)) changed = true;

                // Only an active snooze still needs expiry tracking in the newest-only
                // list. A dismissed record is already suppressed by fingerprint and must
                // NOT be reinserted: doing so would permanently evict a newer alert on
                // every rescan after the record had been trimmed away.
                if (!_alerts.Contains(existing)
                    && existing.SnoozedUntil is not null && !existing.Dismissed)
                {
                    _alerts.Insert(0, existing);
                    TrimNewest();
                }
            }
            else
            {
                if (existing is not null)
                {
                    _alerts.Remove(existing);
                    UntrackSuppressed(fingerprint);
                }
                result = new DealAlert
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Module = opportunity.Module,
                    ItemId = opportunity.ItemId,
                    // Target is the real sell city (used by watch rules); keep the city-to-city
                    // route as the display label when the producer supplied one.
                    Route = opportunity.TargetLabel ?? opportunity.Target,
                    Character = character,
                    Profit = opportunity.ExpectedProfit,
                    Roi = opportunity.RoiPercent,
                    RaisedAt = now,
                    Fingerprint = fingerprint,
                    // A material profit move replaces the alert but must not silently
                    // discard a snooze the user set on the previous record, nor its
                    // pending "hidden by snooze" announcement.
                    SnoozedUntil = existing?.SnoozedUntil,
                    VisibleAtLastScan = existing?.VisibleAtLastScan ?? true
                };
                _alerts.Insert(0, result);
                TrimNewest();
                if (result.Dismissed || result.SnoozedUntil is not null) TrackSuppressed(result);
                changed = true;
            }
        }
        UpdateSnoozeTimer();
        // Subscribers may re-enter the alert list; never invoke them under the lock.
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    /// <summary>Keep only the 100 newest alerts in the visible list.</summary>
    private void TrimNewest()
    {
        if (_alerts.Count > MaxAlerts) _alerts.RemoveRange(MaxAlerts, _alerts.Count - MaxAlerts);
    }

    /// <summary>Suppression keys are bounded FIFO so the set cannot grow without limit.</summary>
    private void TrackSuppressed(DealAlert alert)
    {
        if (_suppressedByFingerprint.TryGetValue(alert.Fingerprint, out var node))
        {
            node.Value = alert;
            _suppressed.Remove(node);
            _suppressed.AddFirst(node);
            return;
        }
        var added = _suppressed.AddFirst(alert);
        _suppressedByFingerprint.Add(alert.Fingerprint, added);
        while (_suppressed.Count > MaxSuppressed)
        {
            var oldest = _suppressed.Last!;
            _suppressed.RemoveLast();
            _suppressedByFingerprint.Remove(oldest.Value.Fingerprint);
        }
    }

    private void UntrackSuppressed(string fingerprint)
    {
        if (!_suppressedByFingerprint.Remove(fingerprint, out var node)) return;
        _suppressed.Remove(node);
    }

    public void Dismiss(string id)
    {
        bool changed;
        lock (_gate)
        {
            var alert = _alerts.FirstOrDefault(entry => entry.Id == id);
            changed = alert is not null;
            if (alert is not null)
            {
                alert.Dismissed = true;
                alert.VisibleAtLastScan = false;
                TrackSuppressed(alert);
            }
        }
        UpdateSnoozeTimer();
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Snooze(string id, DateTimeOffset until)
    {
        bool changed;
        lock (_gate)
        {
            var alert = _alerts.FirstOrDefault(entry => entry.Id == id);
            changed = alert is not null;
            if (alert is not null)
            {
                alert.SnoozedUntil = until;
                // Snooze's Changed event tells subscribers the alert is now hidden; the
                // expiry poll below fires Changed once to reveal it when the time elapses.
                alert.VisibleAtLastScan = false;
                TrackSuppressed(alert);
            }
        }
        UpdateSnoozeTimer();
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Expiry pass for snoozed alerts. Called periodically by the internal poll and callable
    /// directly for deterministic control. Every snooze that has elapsed runs the same
    /// hidden->visible transition used by the dedup scan, and Changed fires once for the
    /// whole pass when at least one alert became visible again. Repeated calls are inert:
    /// only the actual hidden->visible edge fires, and dismissed alerts are never touched.
    /// </summary>
    public void CheckSnoozeExpiry(DateTimeOffset now)
    {
        bool changed = false;
        lock (_gate)
        {
            // A snoozed alert evicted from the newest-only list must still reappear when
            // its snooze elapses, without waiting for a fresh Raise with its fingerprint.
            foreach (var suppressed in _suppressed.ToArray())
            {
                if (!suppressed.Dismissed && suppressed.SnoozedUntil is not null
                    && suppressed.SnoozedUntil <= now && !_alerts.Contains(suppressed))
                {
                    _alerts.Insert(0, suppressed);
                }
            }
            TrimNewest();

            foreach (var alert in _alerts.ToArray())
            {
                if (alert.Dismissed || alert.SnoozedUntil is null) continue;
                if (alert.SnoozedUntil <= now && TransitionToVisible(alert, now)) changed = true;
            }
        }
        UpdateSnoozeTimer();
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The single hidden->visible transition shared by Raise's dedup scan and the expiry
    /// pass. Returns true only on the edge where a snoozed alert becomes visible again,
    /// so Changed is announced exactly once no matter which path observes the expiry.
    /// </summary>
    private static bool TransitionToVisible(DealAlert alert, DateTimeOffset now)
    {
        var isVisibleNow = !alert.Dismissed
            && (alert.SnoozedUntil is null || alert.SnoozedUntil <= now);
        var fire = !alert.VisibleAtLastScan && isVisibleNow
                   && !alert.Dismissed && alert.SnoozedUntil is not null;
        alert.VisibleAtLastScan = isVisibleNow;
        return fire;
    }

    /// <summary>Run the poll only while some non-dismissed alert still has a future snooze.</summary>
    private void UpdateSnoozeTimer()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (PendingSnoozeExists())
                _snoozeTimer ??= new Timer(_ => OnSnoozeTimerTick(),
                    null, SnoozePollInterval, SnoozePollInterval);
            else
            {
                _snoozeTimer?.Dispose();
                _snoozeTimer = null;
            }
        }
    }

    /// <summary>
    /// A future snooze still counts after the alert has been trimmed out of the newest-100
    /// list: it lives on in _suppressed and CheckSnoozeExpiry reinserts it on expiry. Counting
    /// _alerts alone let the poll die on eviction, so the reinsertion pass never ran.
    /// Caller holds _gate (or uses the locked seam below).
    /// </summary>
    private bool PendingSnoozeExists() => _alerts.Concat(_suppressed)
        .Any(alert => !alert.Dismissed && alert.SnoozedUntil is not null
                      && alert.SnoozedUntil > DateTimeOffset.UtcNow);

    /// <summary>Test seam: a non-dismissed alert still has a future snooze to expire.</summary>
    internal bool HasPendingSnooze
    {
        get { lock (_gate) return PendingSnoozeExists(); }
    }

    /// <summary>Test seam: the self-contained expiry poll is currently running.</summary>
    internal bool IsSnoozeTimerActive
    {
        get { lock (_gate) return _snoozeTimer is not null; }
    }

    /// <summary>
    /// Timer-created callback. A throwing Changed subscriber must not fault the thread-pool
    /// callback and terminate the process, so it is logged here. CheckSnoozeExpiry itself is
    /// deliberately left unguarded: its direct (test-driven) callers keep their exceptions.
    /// </summary>
    internal void OnSnoozeTimerTick()
    {
        try
        {
            CheckSnoozeExpiry(DateTimeOffset.UtcNow);
        }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(AlertCenter), exception);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _snoozeTimer?.Dispose();
            _snoozeTimer = null;
        }
    }
}
