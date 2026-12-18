using AlbionProfit.App.Calc;

namespace AlbionProfit.App.Services;

public sealed class DealAlert
{
    public required string Id { get; init; }

    public required string Module { get; init; }

    public required string ItemId { get; init; }

    public required string Route { get; init; }

    public double Profit { get; set; }

    public double Roi { get; set; }

    public DateTimeOffset RaisedAt { get; set; }

    public string Fingerprint { get; set; } = "";

    public bool Dismissed { get; set; }

    public DateTimeOffset? SnoozedUntil { get; set; }
}

/// <summary>In-app alert list with deduplication, dismiss and snooze.</summary>
public sealed class AlertCenter
{
    private readonly object _gate = new();
    private readonly List<DealAlert> _alerts = [];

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

    public DealAlert Raise(Opportunity opportunity, DateTimeOffset now)
    {
        var fingerprint = $"{opportunity.Module}|{opportunity.ItemId}|{opportunity.Target}";
        DealAlert result;
        var changed = false;
        lock (_gate)
        {
            // Include dismissed alerts: otherwise the next scan recreates a dismissed deal.
            var existing = _alerts.FirstOrDefault(alert => alert.Fingerprint == fingerprint);
            var change = existing is null ? 1d
                : Math.Abs(existing.Profit - opportunity.ExpectedProfit) / Math.Max(1, Math.Abs(existing.Profit));
            if (existing is not null && change <= 0.05)
            {
                if (!existing.Dismissed) existing.Roi = opportunity.RoiPercent;
                result = existing; // deduplicated (and dismissal honoured) until profit moves materially
            }
            else
            {
                if (existing is not null) _alerts.Remove(existing);
                result = new DealAlert
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Module = opportunity.Module,
                    ItemId = opportunity.ItemId,
                    Route = opportunity.Target,
                    Profit = opportunity.ExpectedProfit,
                    Roi = opportunity.RoiPercent,
                    RaisedAt = now,
                    Fingerprint = fingerprint
                };
                _alerts.Insert(0, result);
                if (_alerts.Count > 100) _alerts.RemoveRange(100, _alerts.Count - 100);
                changed = true;
            }
        }
        // Subscribers may re-enter the alert list; never invoke them under the lock.
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public void Dismiss(string id)
    {
        bool changed;
        lock (_gate)
        {
            var alert = _alerts.FirstOrDefault(entry => entry.Id == id);
            changed = alert is not null;
            if (alert is not null) alert.Dismissed = true;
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
            if (alert is not null) alert.SnoozedUntil = until;
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }
}
