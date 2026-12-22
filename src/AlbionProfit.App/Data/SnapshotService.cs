using System.Collections.Concurrent;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using System.Security.Cryptography;
using System.Text;

namespace AlbionProfit.App.Data;

public sealed class SnapshotOptions
{
    public string Server { get; set; } = "europe";

    public IReadOnlyList<string> Locations { get; set; } = AodpOptions.DefaultLocations;

    public IReadOnlyList<int> Qualities { get; set; } = [1, 2, 3, 4, 5];

    /// <summary>UTC hours for the twice-daily full baseline.</summary>
    public int[] BaselineHoursUtc { get; set; } = [6, 18];

    public TimeSpan HotSetInterval { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan LiveFreshnessTtl { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan RestFreshnessTtl { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Upper bound for a coalesced on-demand load. The shared work ignores any single
    /// caller's token, so a timeout is what guarantees it always settles and its
    /// coalescing entry is removed even when the server stalls after sending headers.
    /// </summary>
    public TimeSpan OnDemandLoadTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Owns the market data rhythm: a twice-daily full baseline, a frequently refreshed
/// hot set, coalesced on-demand reads, and a freshness index that lets a live order
/// suppress a REST refetch. The future Photon capture feeds ObserveLiveOrderAsync.
/// </summary>
public sealed class SnapshotService
{
    private readonly AodpClient _client;
    private readonly IMarketQuoteStore _store;
    private readonly ITimeSource _time;
    private readonly SnapshotOptions _options;
    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<MarketQuote>>>> _inFlight = new(StringComparer.Ordinal);

    public SnapshotService(
        AodpClient client,
        IMarketQuoteStore store,
        ITimeSource time,
        SnapshotOptions? options = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _options = options ?? new SnapshotOptions();
    }

    /// <summary>Live server binding; changing it redirects all subsequent snapshot reads.</summary>
    public string Server
    {
        get => _options.Server;
        set => _options.Server = string.IsNullOrWhiteSpace(value) ? "europe" : value.Trim();
    }

    public AodpQuery DefaultQuery => new() { Locations = _options.Locations, Qualities = _options.Qualities };

    public async Task<int> RefreshBaselineAsync(IReadOnlyList<string> marketableIds,
        CancellationToken cancellationToken = default, string? server = null)
    {
        server ??= _options.Server;
        var written = await RefreshAsync(marketableIds, DefaultQuery, cancellationToken, server).ConfigureAwait(false);
        // AodpClient batches ids internally; refresh the whole universe so no item keeps normal = 0.
        await RefreshNormalsAsync(marketableIds, cancellationToken, server).ConfigureAwait(false);
        await _store.SetLastRefreshAsync(server, "baseline", _time.UtcNow, cancellationToken).ConfigureAwait(false);
        return written;
    }

    /// <summary>Builds and stores the monthly normal price per item/quality from daily history.</summary>
    public async Task<int> RefreshNormalsAsync(
        IReadOnlyList<string> itemIds, CancellationToken cancellationToken = default, string? server = null)
    {
        if (itemIds.Count == 0) return 0;
        server ??= _options.Server;
        var query = new AodpQuery
        {
            Locations = _options.Locations,
            Qualities = [1, 2, 3, 4, 5],
            TimeScale = "24",
            Count = 30
        };
        var blocks = await _client.GetHistoryDataAsync(itemIds, query, cancellationToken, server).ConfigureAwait(false);
        var now = _time.UtcNow;
        var normals = new List<MarketNormal>();
        foreach (var group in blocks.GroupBy(block => (block.ItemId, block.Quality)))
        {
            var points = group.SelectMany(block => (block.Data ?? []).Select(point =>
                    ParseOrderDate(point.Timestamp) is { } day
                        ? new DailyCityAverage(block.Location, day,
                            (long)Math.Round(point.AvgPrice), point.ItemCount)
                        : (DailyCityAverage?)null))
                .Where(point => point is not null)
                .Select(point => point!)
                .ToArray();
            var normal = PriceCleaner.MonthlyNormal(points, now);
            if (normal <= 0) continue;
            normals.Add(new MarketNormal(server, group.Key.ItemId, group.Key.Quality, normal,
                PriceCleaner.Volume7d(points, now), now));
        }
        await _store.SetNormalsAsync(server, normals, cancellationToken).ConfigureAwait(false);
        return normals.Count;
    }

    public async Task<int> RefreshHotSetAsync(IReadOnlyList<string> hotIds,
        CancellationToken cancellationToken = default, string? server = null)
    {
        server ??= _options.Server;
        var written = await RefreshAsync(hotIds, DefaultQuery, cancellationToken, server).ConfigureAwait(false);
        await _store.SetLastRefreshAsync(server, "hotset", _time.UtcNow, cancellationToken).ConfigureAwait(false);
        return written;
    }

    /// <summary>On-demand read; identical concurrent requests share one pipeline.</summary>
    public async Task<IReadOnlyList<MarketQuote>> GetQuotesAsync(
        IReadOnlyList<string> itemIds,
        AodpQuery? query = null,
        CancellationToken cancellationToken = default,
        string? server = null)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        server ??= _options.Server;
        var resolvedQuery = query ?? DefaultQuery;
        // The server is part of the coalescing signature: an in-flight read for the old
        // server must not be handed to a caller after a rebind.
        var key = CoalescingKey(itemIds, resolvedQuery, server);
        var lazy = _inFlight.GetOrAdd(key, unused => new Lazy<Task<IReadOnlyList<MarketQuote>>>(
            () =>
            {
                // Shared work must not be cancelled by the first caller's token, but a
                // stalled server must not pin this key forever either: the timeout token
                // always settles the load, so the caller's finally removes the entry.
                var timeout = new CancellationTokenSource(_options.OnDemandLoadTimeout);
                var load = LoadQuotesAsync(itemIds, resolvedQuery, timeout.Token, server);
                _ = load.ContinueWith(_ => timeout.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return load;
            },
            LazyThreadSafetyMode.ExecutionAndPublication));

        // Remove the dead key in the caller's finally, NOT in a queued ContinueWith:
        // ExecuteSynchronously is only a hint, so under thread-pool pressure a caller
        // could resume before the continuation removed the entry and receive a stale
        // cancelled task. Awaiting lazy.Value here makes removal complete before any
        // caller's await resumes. TryRemove with the (key, lazy) pair leaves a newer
        // replacement's coalescing untouched.
        try
        {
            return await lazy.Value.ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<IReadOnlyList<MarketQuote>>>>(key, lazy));
        }
    }

    /// <summary>
    /// Seam for the ported Photon capture: an observed order marks its key fresh so
    /// the REST layer skips that key until the freshness window expires.
    /// </summary>
    public async Task ObserveLiveOrderAsync(
        string itemId,
        string location,
        int quality,
        long sellPriceMin,
        long buyPriceMax,
        DateTimeOffset? observedAt = null,
        CancellationToken cancellationToken = default,
        string characterName = "",
        string? server = null)
    {
        server ??= _options.Server;
        var now = _time.UtcNow;
        var quote = new MarketQuote(
            server, itemId, location, quality,
            sellPriceMin, observedAt, buyPriceMax, observedAt,
            now, QuoteSource.Live, (now + _options.LiveFreshnessTtl).ToUnixTimeMilliseconds(),
            characterName);
        await _store.UpsertQuotesAsync([quote], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Background rhythm. Hot-set ids come from the profile, watchlist and open views.</summary>
    public async Task RunAsync(
        ItemCatalog catalog,
        Func<CancellationToken, Task<IReadOnlyList<string>>> hotSetProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(hotSetProvider);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // Pin this iteration's server. RebindServerAsync may change the live
                // option while a refresh is in flight; every read and write below must
                // stay on the server the iteration started with.
                var server = _options.Server;
                var now = _time.UtcNow;
                var lastBaseline = await _store.GetLastRefreshAsync(server, "baseline", cancellationToken).ConfigureAwait(false);
                var lastHot = await _store.GetLastRefreshAsync(server, "hotset", cancellationToken).ConfigureAwait(false);

                // The hot set is what the views actually use, so refresh it before the
                // full-catalogue baseline: a due baseline must not delay profile items.
                if (lastHot is null || now - lastHot.Value >= _options.HotSetInterval)
                    await RefreshHotSetAsync(await hotSetProvider(cancellationToken).ConfigureAwait(false),
                        cancellationToken, server).ConfigureAwait(false);

                if (IsBaselineDue(now, lastBaseline))
                    await RefreshBaselineAsync(catalog.MarketableIds, cancellationToken, server).ConfigureAwait(false);

                // Recompute after the work: stale pre-refresh state produced a 1 s busy loop.
                var nextNow = _time.UtcNow;
                var refreshedBaseline = await _store.GetLastRefreshAsync(server, "baseline", cancellationToken).ConfigureAwait(false);
                var refreshedHot = await _store.GetLastRefreshAsync(server, "hotset", cancellationToken).ConfigureAwait(false);
                await _time.DelayAsync(DelayUntil(nextNow, refreshedBaseline, refreshedHot), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // One AODP/SQLite failure must not fault the background loop permanently.
                CaptureLog.WriteError(typeof(SnapshotService), exception);
                try
                {
                    await _time.DelayAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    internal DateTimeOffset NextBaselineUtc(DateTimeOffset now)
    {
        var hours = _options.BaselineHoursUtc.OrderBy(hour => hour).ToArray();
        if (hours.Length == 0) throw new InvalidOperationException("At least one baseline hour is required.");

        var midnight = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        foreach (var hour in hours)
        {
            var candidate = midnight.AddHours(hour);
            if (candidate > now) return candidate;
        }
        return midnight.AddDays(1).AddHours(hours[0]);
    }

    internal bool IsBaselineDue(DateTimeOffset now, DateTimeOffset? lastBaseline) =>
        lastBaseline is null
        || lastBaseline.Value > now
        || now >= NextBaselineUtc(lastBaseline.Value)
        || now - lastBaseline.Value >= TimeSpan.FromHours(12);

    internal TimeSpan DelayUntil(DateTimeOffset now, DateTimeOffset? lastBaseline, DateTimeOffset? lastHot)
    {
        var nextBaseline = lastBaseline is null ? now : NextBaselineUtc(now);
        var nextHot = lastHot is null ? now : lastHot.Value + _options.HotSetInterval;
        var target = nextBaseline < nextHot ? nextBaseline : nextHot;
        var delay = target - now;
        return delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1);
    }

    private async Task<int> RefreshAsync(IReadOnlyList<string> itemIds, AodpQuery query,
        CancellationToken cancellationToken, string server)
    {
        if (itemIds.Count == 0) return 0;

        var now = _time.UtcNow;
        var fresh = await _store.GetFreshKeysAsync(server, now.ToUnixTimeMilliseconds(), cancellationToken)
            .ConfigureAwait(false);

        var needed = itemIds
            .Where(id => query.Qualities.Any(quality =>
                query.Locations.Any(location => !fresh.Contains(MarketQuote.KeyFor(id, location, quality)))))
            .ToArray();
        if (needed.Length == 0) return 0;

        var prices = await _client.GetPricesAsync(needed, query, cancellationToken, server).ConfigureAwait(false);
        var restFreshUntil = (now + _options.RestFreshnessTtl).ToUnixTimeMilliseconds();
        var quotes = new List<MarketQuote>();
        foreach (var price in prices)
        {
            if (fresh.Contains(MarketQuote.KeyFor(price.ItemId, price.City, price.Quality))) continue; // live wins
            quotes.Add(new MarketQuote(
                server,
                price.ItemId,
                price.City,
                price.Quality,
                price.SellPriceMin,
                ParseOrderDate(price.SellPriceMinDate),
                price.BuyPriceMax,
                ParseOrderDate(price.BuyPriceMaxDate),
                now,
                QuoteSource.Rest,
                restFreshUntil));
        }

        // Re-check freshness inside the write transaction so a live observation arriving
        // during the REST fetch is never downgraded to a resting order.
        await _store.UpsertRestQuotesAsync(quotes, now.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);
        return quotes.Count;
    }

    private async Task<IReadOnlyList<MarketQuote>> LoadQuotesAsync(
        IReadOnlyList<string> itemIds, AodpQuery query, CancellationToken cancellationToken, string server)
    {
        await RefreshAsync(itemIds, query, cancellationToken, server).ConfigureAwait(false);
        return await _store.GetQuotesAsync(server, itemIds, query.Locations, query.Qualities, cancellationToken)
            .ConfigureAwait(false);
    }

    private static string CoalescingKey(IReadOnlyList<string> itemIds, AodpQuery query, string server)
    {
        var input = server + "|" + string.Join("|", itemIds.OrderBy(id => id, StringComparer.Ordinal))
                    + "?" + query.ToQueryString();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    private static DateTimeOffset? ParseOrderDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsed) && parsed.Year > 1
            ? parsed
            : null;
    }
}
