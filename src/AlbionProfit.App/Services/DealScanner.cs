using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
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
        // Max buy is a per-unit threshold. RequiredSilver is a unit price for flips but
        // whole-order capital for craft/transport/enchanting, so normalize before comparing.
        if (rule.MaxBuyPrice > 0 && ActualProfitBasis.PerUnitBuyPrice(opportunity) > rule.MaxBuyPrice) return false;
        return opportunity.RoiPercent >= rule.MinMarginPercent;
    }
}

/// <summary>Periodic scanner: hot set + watchlist through the shared rules and doability filters.</summary>
public sealed class DealScanner : IDisposable
{
    /// <summary>Upper bound for how long shutdown waits on an in-flight scan.</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly ITimeSource _time;
    private readonly Func<CancellationToken, Task<IReadOnlyList<Opportunity>>> _collector;
    private readonly Func<Opportunity, DoabilityVerdict> _doability;
    private readonly Func<AlertSettings> _settings;
    private readonly Func<string, IReadOnlyList<WatchRule>> _rules;
    private readonly AlertCenter _alerts;
    private readonly object _lifecycleGate = new();
    private DateTimeOffset? _lastScan;
    private Timer? _timer;
    private int _scanning;
    private CancellationTokenSource? _tickCts;
    private Task? _runningTask;
    private bool _stopped;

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

    public void StartMonitoring()
    {
        var interval = ScanInterval();
        lock (_lifecycleGate)
        {
            _stopped = false;
            _tickCts?.Dispose();
            _tickCts = new CancellationTokenSource();
            _timer?.Dispose();
            _timer = new Timer(_ => Tick(), null, interval, interval);
        }
    }

    private TimeSpan ScanInterval() =>
        TimeSpan.FromSeconds(Math.Max(1, _settings().ScanIntervalSeconds));

    /// <summary>
    /// Timer/manual entry point. The scan runs under a wrapper that observes failures and
    /// a cancellation token, so no exception escapes the callback and no alert fires after
    /// monitoring stopped.
    /// </summary>
    private void Tick()
    {
        CancellationToken token;
        lock (_lifecycleGate)
        {
            if (_stopped) return;
            token = _tickCts?.Token ?? CancellationToken.None;
            // A timer tick must never start a second scan while one is still collecting.
            if (_runningTask is not null && !_runningTask.IsCompleted) return;
            _runningTask = RunTickAsync(token);
        }
    }

    private async Task RunTickAsync(CancellationToken token)
    {
        try
        {
            await CheckAsync(null, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Expected during shutdown; nothing more to do.
        }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(DealScanner), exception);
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
                    CaptureLog.WriteWarn(typeof(DealScanner),
                        $"Scan did not stop within {StopTimeout.TotalSeconds:0} s of shutdown.");
            }
            catch (Exception exception)
            {
                CaptureLog.WriteError(typeof(DealScanner), exception);
            }
        }
        // Only dispose the source once nothing can still register on its token.
        if (running is null || running.IsCompleted) cts?.Dispose();
    }

    /// <summary>Re-arm the timer so a changed ScanIntervalSeconds is picked up without a restart.</summary>
    public void ResetTimer()
    {
        lock (_lifecycleGate)
        {
            if (_timer is null) return;
            var interval = ScanInterval();
            _timer.Dispose();
            _timer = new Timer(_ => Tick(), null, interval, interval);
        }
    }

    public void Check() => Tick();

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
            cancellationToken.ThrowIfCancellationRequested();
            _lastScan = at;
            Scans++;
            var collected = await _collector(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var character = AppServices.Sessions?.CurrentCharacter ?? "";
            var rules = _rules(character);

            // Estimated and actual profit sit side by side whenever the character has
            // a real buy and sell for the item; modules that already supplied an actual
            // basis keep theirs.
            var opportunities = new List<Opportunity>(collected.Count);
            foreach (var entry in collected)
            {
                if (entry.ActualProfit is not null || string.IsNullOrWhiteSpace(character))
                {
                    opportunities.Add(entry);
                    continue;
                }
                var (actual, basis) = await OpportunityCollector.LookupActualAsync(
                    character, entry.ItemId, cancellationToken).ConfigureAwait(false);
                opportunities.Add(actual is null ? entry : entry with { ActualProfit = actual, ProfitBasis = basis });
            }

            foreach (var opportunity in opportunities)
            {
                cancellationToken.ThrowIfCancellationRequested();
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
