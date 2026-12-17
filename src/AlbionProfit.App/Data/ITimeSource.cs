using System.Diagnostics;

namespace AlbionProfit.App.Data;

/// <summary>Clock abstraction so rate limiting and retry timing can be tested without real waits.</summary>
public interface ITimeSource
{
    DateTimeOffset UtcNow { get; }

    long Timestamp { get; }

    TimeSpan Elapsed(long start, long end);

    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

public sealed class SystemTimeSource : ITimeSource
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public long Timestamp => Stopwatch.GetTimestamp();

    public TimeSpan Elapsed(long start, long end) => Stopwatch.GetElapsedTime(start, end);

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        Task.Delay(delay, cancellationToken);
}
