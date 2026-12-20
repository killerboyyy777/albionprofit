using AlbionProfit.App.Data;

namespace AlbionProfit.Tests;

/// <summary>Manual clock: Advance releases every delay whose due time has passed.</summary>
internal sealed class FakeTimeSource : ITimeSource
{
    private readonly object _gate = new();
    private readonly List<PendingDelay> _pending = [];
    private DateTimeOffset _utcNow;
    private long _timestamp;

    public FakeTimeSource(DateTimeOffset? start = null) =>
        _utcNow = start ?? new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    public DateTimeOffset UtcNow
    {
        get { lock (_gate) return _utcNow; }
    }

    public long Timestamp
    {
        get { lock (_gate) return _timestamp; }
    }

    public TimeSpan Elapsed(long start, long end) => TimeSpan.FromTicks(end - start);

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero) return Task.CompletedTask;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pending.Add(new PendingDelay(_timestamp + delay.Ticks, completion));
        }
        cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        return completion.Task;
    }

    public void Advance(TimeSpan amount)
    {
        List<PendingDelay> due;
        lock (_gate)
        {
            _timestamp += amount.Ticks;
            _utcNow += amount;
            due = _pending.Where(p => p.DueAt <= _timestamp).ToList();
            _pending.RemoveAll(p => p.DueAt <= _timestamp);
        }
        foreach (var pending in due) pending.Completion.TrySetResult();
    }

    private sealed record PendingDelay(long DueAt, TaskCompletionSource Completion);
}
