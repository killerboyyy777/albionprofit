using System.Text.Json;
using System.Threading.Channels;
using AlbionProfit.App.Capture;

namespace AlbionProfit.App.Services.AodpUpload;

/// <summary>
/// Bridges captured market orders to AODP with strict data minimisation. Only
/// ItemId / City / Quality / Sell* / Buy* are read from a MarketOrderEvent; the
/// Character field is discarded. A bounded queue and a background pump keep the
/// capture bus and the UI responsive, and a failed batch is dropped, not retried.
/// </summary>
public sealed class AodpMarketUploader : IAsyncDisposable
{
    public const int DefaultCapacity = 1024;
    public const int DefaultMaxBatch = 100;
    public static readonly TimeSpan DefaultBatchInterval = TimeSpan.FromSeconds(5);

    private readonly IAodpIngest _ingest;
    private readonly Func<bool> _isEnabled;
    private readonly int _maxBatch;
    private readonly TimeSpan _batchInterval;
    private readonly Channel<MarketOrderEvent> _queue;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _pump;
    private long _dropped;
    private long _published;

    public AodpMarketUploader(IAodpIngest ingest, Func<bool> isEnabled,
        int capacity = DefaultCapacity, int maxBatch = DefaultMaxBatch,
        TimeSpan? batchInterval = null)
    {
        ArgumentNullException.ThrowIfNull(ingest);
        ArgumentNullException.ThrowIfNull(isEnabled);
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (maxBatch < 1) throw new ArgumentOutOfRangeException(nameof(maxBatch));

        _ingest = ingest;
        _isEnabled = isEnabled;
        _maxBatch = maxBatch;
        _batchInterval = batchInterval ?? DefaultBatchInterval;
        _queue = Channel.CreateBounded<MarketOrderEvent>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            // TryWrite is non-blocking: a full queue refuses the write and we count
            // the drop ourselves (DropWrite would silently discard with TryWrite=true).
            FullMode = BoundedChannelFullMode.Wait
        });
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Events dropped because the bounded queue was full.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>Batches successfully handed to the ingester.</summary>
    public long PublishedCount => Interlocked.Read(ref _published);

    /// <summary>Subscribes to the capture bus; every other captured event stays on the bus.</summary>
    public void Subscribe(IEventBus bus)
    {
        ArgumentNullException.ThrowIfNull(bus);
        bus.Subscribe<MarketOrderEvent>(Observe);
    }

    /// <summary>Non-blocking: capture never waits for the network or the pump.</summary>
    public void Observe(MarketOrderEvent domainEvent)
    {
        // Toggle off means nothing is queued at all (captured data stays local).
        if (!_isEnabled()) return;
        if (!_queue.Writer.TryWrite(domainEvent))
            Interlocked.Increment(ref _dropped);
    }

    private async Task PumpAsync()
    {
        var token = _shutdown.Token;
        try
        {
            while (!token.IsCancellationRequested
                   && await _queue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                if (!_queue.Reader.TryRead(out var first)) continue;
                var batch = new List<MarketOrderEvent>(_maxBatch) { first };

                // Accumulate up to maxBatch orders or the batching window, measured
                // from this batch's first order.
                using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
                window.CancelAfter(_batchInterval);
                while (batch.Count < _maxBatch)
                {
                    try
                    {
                        if (!await _queue.Reader.WaitToReadAsync(window.Token).ConfigureAwait(false))
                            break; // channel completed
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        break; // window elapsed
                    }

                    while (batch.Count < _maxBatch && _queue.Reader.TryRead(out var next))
                        batch.Add(next);
                }

                // Toggle changes take effect at runtime: re-check before publishing.
                if (!_isEnabled()) continue;

                var json = BuildJson(batch);
                try
                {
                    await _ingest.PublishAsync(AodpIngestTopics.MarketOrders, json, token)
                        .ConfigureAwait(false);
                    Interlocked.Increment(ref _published);
                }
                catch (Exception exception)
                {
                    // No retry storm: log at debug level, drop the batch, keep pumping.
                    CaptureLog.WriteWarn(typeof(AodpMarketUploader),
                        $"AODP upload failed; batch dropped: {exception.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Shutdown.
        }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(AodpMarketUploader), exception);
        }
    }

    private static string BuildJson(IReadOnlyList<MarketOrderEvent> batch)
    {
        var orders = new List<MarketOrderEntry>(batch.Count * 2);
        foreach (var domainEvent in batch)
        {
            // Only market fields are read. `domainEvent.Character` is not touched.
            var expires = domainEvent.Timestamp.ToString("O");
            if (domainEvent.SellPrice > 0 && domainEvent.SellAmount > 0)
            {
                orders.Add(new MarketOrderEntry
                {
                    ItemTypeId = domainEvent.ItemId,
                    ItemGroupTypeId = domainEvent.ItemId,
                    LocationId = domainEvent.City,
                    QualityLevel = domainEvent.Quality,
                    EnchantmentLevel = 0,
                    UnitPriceSilver = domainEvent.SellPrice,
                    Amount = domainEvent.SellAmount,
                    AuctionType = "offer",
                    Expires = expires
                });
            }

            if (domainEvent.BuyPrice > 0 && domainEvent.BuyAmount > 0)
            {
                orders.Add(new MarketOrderEntry
                {
                    ItemTypeId = domainEvent.ItemId,
                    ItemGroupTypeId = domainEvent.ItemId,
                    LocationId = domainEvent.City,
                    QualityLevel = domainEvent.Quality,
                    EnchantmentLevel = 0,
                    UnitPriceSilver = domainEvent.BuyPrice,
                    Amount = domainEvent.BuyAmount,
                    AuctionType = "request",
                    Expires = expires
                });
            }
        }

        return JsonSerializer.Serialize(new MarketOrderUpload { Orders = orders });
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _shutdown.Cancel();
        try
        {
            await _pump.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Shutdown must not hang on a slow or unreachable ingester.
        }
        _shutdown.Dispose();
    }
}
