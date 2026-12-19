namespace AlbionProfit.App.Data;

/// <summary>
/// The two AODP limits enforced together: 100 requests/minute and 300 requests/5 minutes.
/// A 429 can extend the pause beyond the buckets' own refill schedule.
/// </summary>
public sealed class AodpRateLimiter
{
    private readonly TokenBucket _minute;
    private readonly TokenBucket _fiveMinutes;
    private readonly ITimeSource _time;
    private readonly object _gate = new();
    private TimeSpan _pauseRemaining;
    private long _pauseCheckedAt;

    public AodpRateLimiter(ITimeSource time, int requestsPerMinute = 100, int requestsPerFiveMinutes = 300)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _minute = new TokenBucket("per-minute", requestsPerMinute, TimeSpan.FromMinutes(1), time);
        _fiveMinutes = new TokenBucket("per-5-minutes", requestsPerFiveMinutes, TimeSpan.FromMinutes(5), time);
        _pauseCheckedAt = time.Timestamp;
    }

    /// <summary>Elapsed-based so it is independent of Stopwatch.Frequency.</summary>
    private TimeSpan RemainingPause()
    {
        var now = _time.Timestamp;
        var elapsed = _time.Elapsed(_pauseCheckedAt, now);
        _pauseCheckedAt = now;
        _pauseRemaining = _pauseRemaining > elapsed ? _pauseRemaining - elapsed : TimeSpan.Zero;
        return _pauseRemaining;
    }

    public async Task AcquireAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TimeSpan? delay;
            lock (_gate)
            {
                delay = Max(_minute.GetDelay(), _fiveMinutes.GetDelay());
                var pause = RemainingPause();
                if (pause > TimeSpan.Zero) delay = Max(delay, pause);

                if (delay is null)
                {
                    // Peek and both consumptions happen under one lock: concurrent callers
                    // cannot both observe a token and then double-consume it.
                    _minute.TryConsume();
                    _fiveMinutes.TryConsume();
                    return;
                }
            }

            await _time.DelayAsync(delay.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Applied by the client when AODP reports RateLimit-Reset or Retry-After.</summary>
    public void Pause(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;
        lock (_gate)
        {
            if (duration > RemainingPause()) _pauseRemaining = duration;
        }
    }

    private static TimeSpan? Max(TimeSpan? left, TimeSpan? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        return left.Value > right.Value ? left : right;
    }
}
