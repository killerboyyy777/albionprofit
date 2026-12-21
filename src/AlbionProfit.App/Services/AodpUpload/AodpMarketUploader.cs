using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using AlbionProfit.App.Capture;

namespace AlbionProfit.App.Services.AodpUpload;

/// <summary>
/// Bridges captured market orders to AODP with strict data minimisation. Only
/// ItemId / City / Quality / Sell* / Buy* / Id / Expires are read from a
/// MarketOrderEvent; the Character field is discarded. Unknown cities and orders
/// without a real auction expiry are skipped rather than sent as bogus data.
/// A bounded queue and a background pump keep the capture bus and the UI
/// responsive, and a failed batch is dropped, not retried.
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
    private long _failed;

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

    /// <summary>Batches the ingester refused (non-2xx POST or transport failure).</summary>
    public long FailedCount => Interlocked.Read(ref _failed);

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
                    // No retry storm: account for the failure, drop the batch, keep
                    // pumping. A refused POST must never be counted as published.
                    Interlocked.Increment(ref _failed);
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
            // Only market fields are read. `domainEvent.Character` is never touched.
            // An unknown city must not be uploaded as a display name, and a packet
            // without a real auction expiry must not be uploaded with the capture
            // time as a bogus expiry.
            if (!AodpLocations.TryGetLocationId(domainEvent.City, out var locationId)
                || domainEvent.Expires is not { } expires)
                continue;

            var (baseId, enchantment) = AodpItemId.Split(domainEvent.ItemId);
            var id = domainEvent.EffectiveId;
            var expiresText = expires.ToString("O", CultureInfo.InvariantCulture);
            var location = locationId.ToString(CultureInfo.InvariantCulture);

            if (domainEvent.SellPrice > 0 && domainEvent.SellAmount > 0)
                orders.Add(CreateEntry(id, domainEvent.ItemId, baseId, enchantment, location,
                    domainEvent.Quality, domainEvent.SellPrice, domainEvent.SellAmount,
                    "offer", expiresText));

            if (domainEvent.BuyPrice > 0 && domainEvent.BuyAmount > 0)
                orders.Add(CreateEntry(id, domainEvent.ItemId, baseId, enchantment, location,
                    domainEvent.Quality, domainEvent.BuyPrice, domainEvent.BuyAmount,
                    "request", expiresText));
        }

        return JsonSerializer.Serialize(new MarketOrderUpload { Orders = orders });
    }

    private static MarketOrderEntry CreateEntry(long id, string itemId, string baseId, int enchantment,
        string location, int quality, long price, long amount, string auctionType, string expires) =>
        new()
        {
            Id = id,
            ItemTypeId = itemId,
            ItemGroupTypeId = baseId,
            LocationId = location,
            QualityLevel = quality,
            EnchantmentLevel = enchantment,
            UnitPriceSilver = price,
            Amount = amount,
            AuctionType = auctionType,
            Expires = expires
        };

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
