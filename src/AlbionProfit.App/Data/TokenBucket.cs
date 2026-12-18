namespace AlbionProfit.App.Data;

/// <summary>A continuously refilling token bucket: capacity tokens per period.</summary>
public sealed class TokenBucket
{
    private readonly int _capacity;
    private readonly double _tokensPerTick;
    private readonly ITimeSource _time;
    private readonly object _gate = new();
    private double _tokens;
    private long _lastRefill;

    public TokenBucket(string name, int capacity, TimeSpan period, ITimeSource time)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (period <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(period));

        Name = name;
        _capacity = capacity;
        _tokensPerTick = (double)capacity / period.Ticks;
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _tokens = capacity;
        _lastRefill = time.Timestamp;
    }

    public string Name { get; }

    /// <summary>Peek at the wait for a token without consuming one.</summary>
    public TimeSpan? GetDelay()
    {
        lock (_gate)
        {
            Refill();
            if (_tokens >= 1d) return null;
            var deficit = 1d - _tokens;
            return TimeSpan.FromTicks((long)Math.Ceiling(deficit / _tokensPerTick));
        }
    }

    /// <summary>Null when a token was consumed, otherwise the wait before the next one.</summary>
    public TimeSpan? TryConsume()
    {
        lock (_gate)
        {
            Refill();
            if (_tokens >= 1d)
            {
                _tokens -= 1d;
                return null;
            }
            var deficit = 1d - _tokens;
            return TimeSpan.FromTicks((long)Math.Ceiling(deficit / _tokensPerTick));
        }
    }

    private void Refill()
    {
        var now = _time.Timestamp;
        var elapsed = _time.Elapsed(_lastRefill, now);
        if (elapsed <= TimeSpan.Zero) return;
        _tokens = Math.Min(_capacity, _tokens + elapsed.Ticks * _tokensPerTick);
        _lastRefill = now;
    }
}
