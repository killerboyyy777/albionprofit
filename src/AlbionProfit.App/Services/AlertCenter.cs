using AlbionProfit.App.Calc;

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
public sealed class AlertCenter
{
    private const int MaxAlerts = 100;
    private const int MaxSuppressed = 200;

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
        var fingerprint = $"{character}|{opportunity.Module}|{opportunity.ItemId}|{opportunity.Target}";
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
                // used to return quietly so no subscriber refreshed. Detect the
                // hidden->visible transition by comparing the visibility last announced
                // with visibility now, and fire Changed once (outside the lock below).
                // "was visible then, is visible now" guards against firing on every scan.
                var isVisibleNow = !existing.Dismissed
                    && (existing.SnoozedUntil is null || existing.SnoozedUntil <= now);
                if (!existing.VisibleAtLastScan && isVisibleNow
                    && !existing.Dismissed && existing.SnoozedUntil is not null)
                {
                    changed = true;
                }
                existing.VisibleAtLastScan = isVisibleNow;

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
                    Route = opportunity.Target,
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
                // next scan that finds the snooze expired fires Changed once to reveal it.
                alert.VisibleAtLastScan = false;
                TrackSuppressed(alert);
            }
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }
}
