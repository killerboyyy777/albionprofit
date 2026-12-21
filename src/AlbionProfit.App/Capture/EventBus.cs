using System.Diagnostics;
using System.Threading.Channels;

namespace AlbionProfit.App.Capture;

public interface IEventBus
{
    void Subscribe<T>(Action<T> handler);

    void Subscribe<T>(Func<T, Task> handler);

    /// <summary>
    /// Queues one work item per subscribed handler and completes when every queued item
    /// has run or has been dropped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The bulk queue is bounded. When it is full, or after the bus is disposed, a bulk
    /// handler delivery is refused: no handler runs for that delivery and the returned task
    /// still completes successfully once every accepted delivery has run and every
    /// refused delivery has been accounted for. Callers must not treat a successful
    /// task as proof that every handler ran. <see cref="EventBus.DroppedCount"/> counts
    /// bulk events with at least one refused delivery; <see cref="EventBus.PublishedCount"/>
    /// counts events with at least one accepted delivery.
    /// </para>
    /// <para>
    /// Control events (currently <see cref="CharacterDetectedEvent"/>) take a separate
    /// unbounded priority lane: they are never refused, never counted as dropped and are
    /// drained before bulk traffic, so a flooded market/trade queue cannot lose a character
    /// switch.
    /// </para>
    /// <para>
    /// Backpressure is applied to the publisher only by cancellation: the bus never
    /// blocks the capture thread or grows the bulk queue past its capacity. A handler fault
    /// is logged and does not stall the single-consumer pump or hide later events.
    /// </para>
    /// </remarks>
    Task PublishAsync<T>(T domainEvent, CancellationToken cancellationToken = default);
}

/// <summary>
/// In-process fan-out from parsed packets to domain handlers. Bulk work is queued FIFO
/// and drained by a single consumer, so handlers never overlap and run in publish order;
/// control work uses an unbounded priority lane drained first. A faulting handler is
/// logged and cannot stall the pump or hide later events.
/// </summary>
public sealed class EventBus : IEventBus, IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Type, List<Func<object, Task>>> _handlers = [];
    private readonly Channel<Func<Task>> _bulkQueue;
    private readonly Channel<Func<Task>> _controlQueue;
    private readonly Task _pump;
    private int _disposed;
    private long _dropped;
    private long _published;
    private long _dropWarnings;
    private long _dropWarningStamp;
    private string? _lastDropWarningMessage;

    /// <summary>
    /// Types whose delivery is identity/control critical. They go to the unbounded lane
    /// so a saturated bulk queue can never cost a character switch. Kept here so no
    /// producer or handler has to change.
    /// </summary>
    private static readonly HashSet<Type> ControlEventTypes = [typeof(CharacterDetectedEvent)];

    /// <summary>At most one drop warning per ten seconds, never one per dropped packet.</summary>
    private static readonly long DropWarningInterval = Stopwatch.Frequency * 10;

    public EventBus(int capacity = 1024)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        _bulkQueue = Channel.CreateBounded<Func<Task>>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        _controlQueue = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Bulk events refused while the queue was full (newest-event drop policy).</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    public long PublishedCount => Interlocked.Read(ref _published);

    /// <summary>Emitted (throttled) drop warnings, so tests can assert the throttle.</summary>
    internal long DropWarningCount => Interlocked.Read(ref _dropWarnings);

    /// <summary>Text of the last emitted drop warning, including the running count.</summary>
    internal string? LastDropWarningMessage => Volatile.Read(ref _lastDropWarningMessage);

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

        var isControl = ControlEventTypes.Contains(typeof(T));
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Deliveries signal `settled`, not the caller's task: the counters must be
        // updated before an awaiting caller is released and can read them.
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remaining = snapshot.Length;
        var accepted = 0;
        var refused = 0;
        foreach (var handler in snapshot)
        {
            var queued = handler;
            Func<Task> work = async () =>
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
                    if (Interlocked.Decrement(ref remaining) == 0) settled.TrySetResult();
                }
            };

            var written = isControl
                ? _controlQueue.Writer.TryWrite(work)
                : _bulkQueue.Writer.TryWrite(work);
            if (written)
            {
                accepted++;
                continue;
            }

            // Bulk only. Queue full or bus disposed: refuse this delivery, count it
            // towards the event's remaining work and release the caller instead of
            // blocking the capture thread or growing memory without bound.
            refused++;
            if (Interlocked.Decrement(ref remaining) == 0) settled.TrySetResult();
        }

        // Counters are per event, not per handler delivery, so they describe what
        // callers published and what they lost.
        if (accepted > 0) Interlocked.Increment(ref _published);
        if (!isControl && refused > 0)
        {
            var totalDropped = Interlocked.Increment(ref _dropped);
            WarnDropThrottled(totalDropped);
        }

        // Only the publisher releases the caller, and only after the counters are
        // visible. Never chain an inline continuation that could run on a pump thread.
        if (Volatile.Read(ref remaining) == 0)
            completion.TrySetResult();
        else
            _ = settled.Task.ContinueWith(_ => completion.TrySetResult(),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return completion.Task;
    }

    private void WarnDropThrottled(long totalDropped)
    {
        var now = Stopwatch.GetTimestamp();
        var last = Interlocked.Read(ref _dropWarningStamp);
        if (last != 0 && now - last < DropWarningInterval) return;
        // Only one publisher claims a window; the rest stay silent at 300 pps.
        if (Interlocked.CompareExchange(ref _dropWarningStamp, now, last) != last) return;

        var message = $"Bulk capture event refused; running DroppedCount={totalDropped}";
        Volatile.Write(ref _lastDropWarningMessage, message);
        Interlocked.Increment(ref _dropWarnings);
        CaptureLog.WriteWarn(typeof(EventBus), message);
    }

    private async Task PumpAsync()
    {
        var bulkOpen = true;
        var controlOpen = true;
        while (bulkOpen || controlOpen)
        {
            // Priority lane: drain every control item before touching bulk traffic.
            // Re-checking on each loop means a long bulk backlog cannot delay a switch.
            while (_controlQueue.Reader.TryRead(out var controlWork))
                await controlWork().ConfigureAwait(false);

            if (_bulkQueue.Reader.TryRead(out var bulkWork))
            {
                await bulkWork().ConfigureAwait(false);
                continue;
            }

            if (!bulkOpen)
            {
                if (!controlOpen) break;
                controlOpen = await _controlQueue.Reader.WaitToReadAsync().ConfigureAwait(false);
                continue;
            }
            if (!controlOpen)
            {
                bulkOpen = await _bulkQueue.Reader.WaitToReadAsync().ConfigureAwait(false);
                continue;
            }

            var bulkWait = _bulkQueue.Reader.WaitToReadAsync().AsTask();
            var controlWait = _controlQueue.Reader.WaitToReadAsync().AsTask();
            var winner = await Task.WhenAny(bulkWait, controlWait).ConfigureAwait(false);
            if (winner == bulkWait)
                bulkOpen = await bulkWait.ConfigureAwait(false);
            else
                controlOpen = await controlWait.ConfigureAwait(false);
        }

        // Nothing may be left behind when shutdown completes.
        while (_controlQueue.Reader.TryRead(out var pendingControl))
            await pendingControl().ConfigureAwait(false);
        while (_bulkQueue.Reader.TryRead(out var pendingBulk))
            await pendingBulk().ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _bulkQueue.Writer.TryComplete();
        _controlQueue.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _pump.ConfigureAwait(false);
    }
}
