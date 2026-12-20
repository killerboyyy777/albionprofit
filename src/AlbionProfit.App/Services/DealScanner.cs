using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;

namespace AlbionProfit.App.Services;

public static class WatchRuleMatcher
{
    public static bool Matches(WatchRule rule, Opportunity opportunity)
    {
        if (!string.Equals(rule.ItemId, opportunity.ItemId, StringComparison.Ordinal)) return false;
        if (rule.Quality > 0 && rule.Quality != opportunity.Quality) return false;
        if (!string.IsNullOrEmpty(rule.City)
            && !string.Equals(rule.City, opportunity.Origin, StringComparison.Ordinal)
            && !string.Equals(rule.City, opportunity.Target, StringComparison.Ordinal)) return false;
        if (rule.MaxBuyPrice > 0 && opportunity.RequiredSilver > rule.MaxBuyPrice) return false;
        return opportunity.RoiPercent >= rule.MinMarginPercent;
    }
}

/// <summary>Periodic scanner: hot set + watchlist through the shared rules and doability filters.</summary>
public sealed class DealScanner : IDisposable
{
    private readonly ITimeSource _time;
    private readonly Func<CancellationToken, Task<IReadOnlyList<Opportunity>>> _collector;
    private readonly Func<Opportunity, DoabilityVerdict> _doability;
    private readonly Func<AlertSettings> _settings;
    private readonly Func<string, IReadOnlyList<WatchRule>> _rules;
    private readonly AlertCenter _alerts;
    private DateTimeOffset? _lastScan;
    private Timer? _timer;
    private int _scanning;

    public DealScanner(
        ITimeSource time,
        Func<CancellationToken, Task<IReadOnlyList<Opportunity>>> collector,
        Func<Opportunity, DoabilityVerdict> doability,
        Func<AlertSettings> settings,
        Func<string, IReadOnlyList<WatchRule>> rules,
        AlertCenter alerts)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _collector = collector ?? throw new ArgumentNullException(nameof(collector));
        _doability = doability ?? throw new ArgumentNullException(nameof(doability));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _alerts = alerts ?? throw new ArgumentNullException(nameof(alerts));
    }

    public int Scans { get; private set; }

    public void StartMonitoring() =>
        _timer = new Timer(_ => _ = CheckAsync(), null,
            TimeSpan.FromSeconds(Math.Max(1, _settings().ScanIntervalSeconds)),
            TimeSpan.FromSeconds(Math.Max(1, _settings().ScanIntervalSeconds)));

    public void StopMonitoring()
    {
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>Re-arm the timer so a changed ScanIntervalSeconds is picked up without a restart.</summary>
    public void ResetTimer()
    {
        if (_timer is null) return;
        StopMonitoring();
        StartMonitoring();
    }

    public void Check() => _ = CheckAsync();

    public async Task CheckAsync(DateTimeOffset? now = null, CancellationToken cancellationToken = default)
    {
        var at = now ?? _time.UtcNow;
        var settings = _settings();
        if (_lastScan.HasValue
            && at - _lastScan.Value < TimeSpan.FromSeconds(Math.Max(1, settings.ScanIntervalSeconds)))
            return;

        // A timer tick must never start a second scan while one is still collecting.
        if (Interlocked.Exchange(ref _scanning, 1) != 0) return;
        try
        {
            _lastScan = at;
            Scans++;
            var opportunities = await _collector(cancellationToken).ConfigureAwait(false);
            var character = AppServices.Sessions?.CurrentCharacter ?? "";
            var rules = _rules(character);

            foreach (var opportunity in opportunities)
            {
                if (!settings.IsEnabled(opportunity.Module)) continue;
                if (opportunity.ExpectedProfit < settings.MinProfit || opportunity.RoiPercent < settings.MinRoi) continue;
                if (!_doability(opportunity).Allowed) continue;

                var matching = rules.Where(rule => WatchRuleMatcher.Matches(rule, opportunity)).ToArray();
                if (rules.Count > 0 && matching.Length == 0) continue;

                _alerts.Raise(opportunity, at, character);
            }
        }
        finally
        {
            Volatile.Write(ref _scanning, 0);
        }
    }

    public void Dispose() => StopMonitoring();
}
