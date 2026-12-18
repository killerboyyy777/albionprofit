using System.Threading.Channels;

namespace AlbionProfit.App.Capture;

public interface IEventBus
{
    void Subscribe<T>(Action<T> handler);

    void Subscribe<T>(Func<T, Task> handler);

    Task PublishAsync<T>(T domainEvent, CancellationToken cancellationToken = default);
}

/// <summary>
/// In-process fan-out from parsed packets to domain handlers. Published work is queued
/// FIFO and drained by a single consumer, so handlers never overlap and run in publish
/// order. A faulting handler is logged and cannot stall the queue or hide later events.
/// </summary>
public sealed class EventBus : IEventBus, IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Type, List<Func<object, Task>>> _handlers = [];
    private readonly Channel<Func<Task>> _queue;
    private readonly Task _pump;
    private int _disposed;
    private long _dropped;
    private long _published;

    public EventBus(int capacity = 1024)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        _queue = Channel.CreateBounded<Func<Task>>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Events refused while the queue was full (newest-event drop policy).</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    public long PublishedCount => Interlocked.Read(ref _published);

    public void Subscribe<T>(Action<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Subscribe<T>(domainEvent =>
        {
            handler(domainEvent);
            return Task.CompletedTask;
        });
    }

    public void Subscribe<T>(Func<T, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
        {
            if (!_handlers.TryGetValue(typeof(T), out var list))
                _handlers[typeof(T)] = list = [];
            list.Add(domainEvent => handler((T)domainEvent));
        }
    }

    public Task PublishAsync<T>(T domainEvent, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<object, Task>[] snapshot;
        lock (_gate)
        {
            snapshot = _handlers.TryGetValue(typeof(T), out var list) ? list.ToArray() : [];
        }
        if (snapshot.Length == 0) return Task.CompletedTask;
        Interlocked.Increment(ref _published);

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remaining = snapshot.Length;
        foreach (var handler in snapshot)
        {
            var queued = handler;
            if (!_queue.Writer.TryWrite(async () =>
                {
                    try
                    {
                        await queued(domainEvent!).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        CaptureLog.WriteError(typeof(EventBus), exception);
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref remaining) == 0) completion.TrySetResult();
                    }
                }))
            {
                // Queue full or bus disposed: drop this event and release the caller
                // instead of blocking the capture thread or growing memory without bound.
                Interlocked.Increment(ref _dropped);
                completion.TrySetResult();
            }
        }
        return completion.Task;
    }

    private async Task PumpAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            while (_queue.Reader.TryRead(out var work))
                await work().ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _pump.ConfigureAwait(false);
    }
}
