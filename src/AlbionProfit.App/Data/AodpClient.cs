using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AlbionProfit.App.Data;

/// <summary>
/// Gold prices in the documented AODP ingest shape (albiondata-client lib/gold.go:
/// GoldPricesUpload has Prices []int and Timestamps []int64 Unix seconds). The
/// documented GET endpoint /api/v2/stats/gold returns an array of
/// {price, timestamp} objects instead, so GetGoldAsync projects each point into
/// these parallel arrays.
/// </summary>
public sealed class AodpGold
{
    [JsonPropertyName("Prices")]
    public List<int> Prices { get; init; } = [];

    [JsonPropertyName("Timestamps")]
    public List<long> Timestamps { get; init; } = [];
}

internal sealed record AodpGoldPoint
{
    [JsonPropertyName("price")]
    public long Price { get; init; }

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; init; } = "";

    public bool TryProject(out int price, out long unixSeconds)
    {
        price = 0;
        unixSeconds = 0;
        if (Price <= 0 || Price > int.MaxValue) return false;
        if (!DateTimeOffset.TryParse(Timestamp, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;
        price = (int) Price;
        unixSeconds = parsed.ToUnixTimeSeconds();
        return true;
    }
}

/// <summary>
/// AODP stats client: batches ids into URLs under the limit, enforces both rate limits,
/// honours 429 reset headers, retries transient failures and caches by exact request URL.
/// </summary>
public sealed class AodpClient
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // HttpClient.Timeout stops applying once ResponseHeadersRead has returned the headers,
    // so the body stream needs its own deadline. Fall back to this only when the client has
    // no finite timeout of its own (Timeout.InfiniteTimeSpan / zero).
    private static readonly TimeSpan FallbackBodyReadTimeout = TimeSpan.FromSeconds(30);


    private readonly HttpClient _http;
    private readonly IMarketCache _cache;
    private readonly AodpRateLimiter _limiter;
    private readonly ITimeSource _time;
    private readonly AodpOptions _options;
    private readonly ILogger<AodpClient> _logger;
    private readonly TimeSpan _totalBodyReadTimeout;

    public AodpClient(
        HttpClient http,
        IMarketCache cache,
        AodpRateLimiter limiter,
        ITimeSource time,
        AodpOptions? options = null,
        ILogger<AodpClient>? logger = null,
        TimeSpan? totalBodyReadTimeout = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _limiter = limiter ?? throw new ArgumentNullException(nameof(limiter));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _options = options ?? new AodpOptions();
        _totalBodyReadTimeout = totalBodyReadTimeout ?? _options.TotalBodyReadTimeout;
        _logger = logger ?? NullLogger<AodpClient>.Instance;
    }

    /// <summary>Production HTTP setup. Automatic decompression keeps the normal rate limit.</summary>
    public static HttpClient CreateHttpClient(AodpOptions? options = null)
    {
        var settings = options ?? new AodpOptions();
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip
                                     | DecompressionMethods.Deflate
                                     | DecompressionMethods.Brotli
        };
        var client = new HttpClient(handler) { BaseAddress = new Uri(settings.BaseUrl) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", settings.UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Encoding", settings.AcceptEncoding);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    // The optional server argument lets a refresh pin the base URL it started with.
    // RebindServerAsync can change AodpOptions.Server while batches are still in flight;
    // without a local capture one refresh could hit two different servers.

    public Task<IReadOnlyList<AodpPrice>> GetPricesAsync(
        IReadOnlyList<string> itemIds,
        AodpQuery? query = null,
        CancellationToken cancellationToken = default,
        string? server = null) =>
        GetAsync<AodpPrice>("prices", itemIds, query, _options.PriceCacheTtl, cancellationToken, server);

    /// <summary>
    /// Documented AODP gold endpoint: GET /api/v2/stats/gold. It takes no item ids,
    /// so an empty query keeps the URL clean. Points are projected into the
    /// ingest-style <see cref="AodpGold"/> model (Prices + Unix-second Timestamps).
    /// </summary>
    public async Task<AodpGold> GetGoldAsync(
        CancellationToken cancellationToken = default, string? server = null)
    {
        var points = await GetAsync<AodpGoldPoint>("gold", [], new AodpQuery(),
                _options.GoldCacheTtl, cancellationToken, server, endpointTakesIds: false)
            .ConfigureAwait(false);
        var gold = new AodpGold();
        foreach (var point in points)
        {
            if (point.TryProject(out var price, out var timestamp))
            {
                gold.Prices.Add(price);
                gold.Timestamps.Add(timestamp);
            }
        }
        return gold;
    }

    public Task<IReadOnlyList<AodpOrderbook>> GetOrderbooksAsync(
        IReadOnlyList<string> itemIds,
        AodpQuery? query = null,
        CancellationToken cancellationToken = default,
        string? server = null) =>
        GetAsync<AodpOrderbook>("orderbook", itemIds, query, _options.OrderbookCacheTtl, cancellationToken, server);

    public Task<IReadOnlyList<AodpHistoryBlock>> GetHistoryDataAsync(
        IReadOnlyList<string> itemIds,
        AodpQuery? query = null,
        CancellationToken cancellationToken = default,
        string? server = null) =>
        GetAsync<AodpHistoryBlock>("history", itemIds, query, _options.HistoryCacheTtl, cancellationToken, server);

    public Task<IReadOnlyList<T>> GetHistoryAsync<T>(
        IReadOnlyList<string> itemIds,
        AodpQuery? query = null,
        CancellationToken cancellationToken = default,
        string? server = null) =>
        GetAsync<T>("history", itemIds, query, _options.HistoryCacheTtl, cancellationToken, server);

    public Task<IReadOnlyList<T>> GetOrderbookAsync<T>(
        IReadOnlyList<string> itemIds,
        AodpQuery? query = null,
        CancellationToken cancellationToken = default,
        string? server = null) =>
        GetAsync<T>("orderbook", itemIds, query, _options.OrderbookCacheTtl, cancellationToken, server);

    public async Task<IReadOnlyList<T>> GetAsync<T>(
        string endpoint,
        IReadOnlyList<string> itemIds,
        AodpQuery? query = null,
        TimeSpan? cacheTtl = null,
        CancellationToken cancellationToken = default,
        string? server = null,
        bool endpointTakesIds = true)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var queryString = (query ?? AodpQuery.FromOptions(_options)).ToQueryString();
        var ttl = cacheTtl ?? _options.PriceCacheTtl;
        var baseUrl = ResolveBaseUrl(server);
        // Batches are requested concurrently; the shared rate limiter still hands out one
        // token at a time, so this adds throughput without raising the request rate.
        // An id-based endpoint with no ids must make no request at all: a bare
        // /stats/prices URL asks AODP for its entire dataset. Only id-less endpoints
        // (gold) still need the single empty batch.
        var batches = endpointTakesIds
            ? BatchIds(itemIds, endpoint, queryString, baseUrl)
            : BatchIds(itemIds, endpoint, queryString, baseUrl, emptyIdsProduceBatch: true);
        var pages = await Task.WhenAll(batches.Select(batch =>
                FetchBatchAsync<T>(batch, endpoint, queryString, ttl, baseUrl, cancellationToken)))
            .ConfigureAwait(false);
        return pages.SelectMany(page => page).ToList();
    }

    private string ResolveBaseUrl(string? server)
    {
        // The live option still supplies the URL for its own server, so an explicit
        // BaseUrl override (proxies, tests) keeps working. A pinned older/different
        // server is resolved from its name and is unaffected by a concurrent rebind.
        var pinned = server?.Trim();
        if (string.IsNullOrEmpty(pinned) || string.Equals(pinned, _options.Server,
                StringComparison.OrdinalIgnoreCase))
            return _options.BaseUrl;
        return $"https://{pinned!.ToLowerInvariant()}.albion-online-data.com";
    }

    private async Task<IReadOnlyList<T>> FetchBatchAsync<T>(
        IReadOnlyList<string> batch, string endpoint, string queryString, TimeSpan ttl,
        string baseUrl, CancellationToken cancellationToken)
    {
        var url = BuildUrl(endpoint, batch, queryString, baseUrl);
        var cached = await _cache.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (cached is not null && cached.ExpiresAtUtc > _time.UtcNow)
        {
            try { return Deserialize<T>(cached.Payload); }
            catch (JsonException)
            {
                // A captive portal / truncated body must not poison the cache for the
                // whole TTL: evict it so the next call refetches.
                await _cache.InvalidateAsync(url, cancellationToken).ConfigureAwait(false);
                cached = null;
            }
        }

        (string Json, IReadOnlyList<T> Parsed) fetched;
        try
        {
            fetched = await FetchWithRetryAsync<T>(() => CreateRequest(url), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AodpTransientException or AodpRateLimitException
                                          && cached is not null)
        {
            // A failed refresh, exhausted rate limit, malformed body or timed-out body read
            // must never make a known price disappear.
            _logger.LogWarning(exception, "AODP {Endpoint} failed; serving stale cache for {Count} ids.", endpoint, batch.Count);
            try { return Deserialize<T>(cached.Payload); }
            catch (JsonException)
            {
                // An expired cached payload that is malformed must not keep poisoning the
                // stale-cache fallback. Evict it so a later fetch repopulates the cache,
                // then surface the categorized AODP failure, not a raw parse exception.
                await _cache.InvalidateAsync(url, cancellationToken).ConfigureAwait(false);
                throw exception;
            }
        }

        // Only a fully deserialized 200 body reaches here; malformed JSON is caught by the
        // retry loop and never cached, so it cannot be replayed on every later call.
        await _cache.PutAsync(url, fetched.Json, _time.UtcNow, ttl, cancellationToken).ConfigureAwait(false);
        return fetched.Parsed;
    }

    /// <summary>
    /// Splits ids so no generated URL exceeds <see cref="AodpOptions.MaxUrlLength"/>.
    /// An empty id list yields no batches for id-based endpoints; only id-less endpoints
    /// (gold) opt into the single empty batch via <paramref name="emptyIdsProduceBatch"/>.
    /// </summary>
    internal List<List<string>> BatchIds(IReadOnlyList<string> itemIds, string endpoint, string queryString,
        string? baseUrl = null, bool emptyIdsProduceBatch = false)
    {
        var prefixLength = BuildUrl(endpoint, [], queryString, baseUrl).Length + 1; // the '/' before the id list
        var batches = new List<List<string>>();
        if (itemIds.Count == 0)
        {
            // Id-less endpoints still need one request; id-based ones must not ask AODP
            // for the whole dataset by emitting a bare /stats/{endpoint} URL.
            if (emptyIdsProduceBatch) batches.Add([]);
            return batches;
        }
        var current = new List<string>();
        var length = prefixLength;

        foreach (var id in itemIds)
        {
            var encodedLength = Uri.EscapeDataString(id).Length;
            var addition = encodedLength + (current.Count == 0 ? 0 : 1);
            if (current.Count > 0 && length + addition > _options.MaxUrlLength)
            {
                batches.Add(current);
                current = [];
                length = prefixLength;
                addition = encodedLength;
            }

            if (prefixLength + addition > _options.MaxUrlLength)
                throw new ArgumentException(
                    $"Item id '{id}' alone exceeds the {_options.MaxUrlLength}-character URL limit.",
                    nameof(itemIds));

            current.Add(id);
            length += addition;
        }

        if (current.Count > 0) batches.Add(current);
        return batches;
    }

    internal string BuildUrl(string endpoint, IReadOnlyList<string> itemIds, string queryString,
        string? baseUrl = null)
    {
        var url = new StringBuilder((baseUrl ?? _options.BaseUrl).TrimEnd('/'))
            .Append("/api/v2/stats/")
            .Append(endpoint.Trim('/'));
        if (itemIds.Count > 0)
            url.Append('/').Append(string.Join(",", itemIds.Select(Uri.EscapeDataString)));
        if (!string.IsNullOrEmpty(queryString))
            url.Append('?').Append(queryString);
        return url.ToString();
    }

    /// <summary>RateLimit-Reset is either delta seconds or a Unix timestamp; Retry-After is standard.</summary>
    internal TimeSpan? ParseRetryDelay(HttpResponseMessage response)
    {
        var delay = ParseRetryDelayCore(response);
        return delay.HasValue ? ClampPause(delay.Value) : null;
    }

    private TimeSpan ClampPause(TimeSpan delay) =>
        delay < TimeSpan.Zero ? TimeSpan.Zero
        : delay > _options.MaxRetryPause ? _options.MaxRetryPause
        : delay;

    private TimeSpan? ParseRetryDelayCore(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is not null)
        {
            if (retryAfter.Delta is { } delta && delta >= TimeSpan.Zero) return delta;
            if (retryAfter.Date is { } date) return UntilNow(date);
        }

        foreach (var name in new[] { "RateLimit-Reset", "X-RateLimit-Reset" })
        {
            if (!response.Headers.TryGetValues(name, out var values)) continue;
            foreach (var raw in values)
            {
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                    && double.IsFinite(seconds))
                {
                    if (seconds > 1_000_000_000d)
                    {
                        // (long)1e19 overflows to long.MinValue and FromUnixTimeSeconds throws.
                        // Clamp to the Unix range; ClampPause later bounds the actual wait.
                        var unix = Math.Min(seconds, DateTimeOffset.MaxValue.ToUnixTimeSeconds());
                        return UntilNow(DateTimeOffset.FromUnixTimeSeconds((long) unix));
                    }
                    return TimeSpan.FromSeconds(Math.Clamp(seconds, 0d, _options.MaxRetryPause.TotalSeconds));
                }
                if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return UntilNow(date);
            }
        }

        return null;
    }

    private TimeSpan UntilNow(DateTimeOffset instant)
    {
        var wait = instant - _time.UtcNow;
        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }

    private HttpRequestMessage CreateRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!request.Headers.Contains("Accept-Encoding"))
            request.Headers.TryAddWithoutValidation("Accept-Encoding", _options.AcceptEncoding);
        if (request.Headers.UserAgent.Count == 0)
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<(string Json, IReadOnlyList<T> Parsed)> FetchWithRetryAsync<T>(
        Func<HttpRequestMessage> requestFactory, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            await _limiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
            using var request = requestFactory();

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when ((exception is HttpRequestException or OperationCanceledException)
                                              && !cancellationToken.IsCancellationRequested)
            {
                if (attempt >= _options.MaxRetries)
                    throw new AodpTransientException("AODP network request failed after retries.", exception);
                _logger.LogWarning(exception, "AODP network failure on attempt {Attempt}; retrying.", attempt + 1);
                await _time.DelayAsync(ComputeBackoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                if ((int)response.StatusCode == 429)
                {
                    var delay = ParseRetryDelay(response) ?? ComputeBackoff(attempt);
                    _limiter.Pause(delay);
                    if (attempt >= _options.MaxRetries)
                        throw new AodpRateLimitException(delay, "AODP rate limit exceeded after retries.");
                    await _time.DelayAsync(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500)
                {
                    if (attempt >= _options.MaxRetries)
                        throw new AodpTransientException($"AODP returned {(int)response.StatusCode} after retries.");
                    await _time.DelayAsync(ComputeBackoff(attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    throw new AodpException(response.StatusCode,
                        $"AODP returned {(int)response.StatusCode} for {request.RequestUri}");

                try
                {
                    var json = await ReadCappedAsync(response.Content, cancellationToken).ConfigureAwait(false);
                    // Deserialize inside the retry loop: a truncated/malformed 200 body is a
                    // refetchable transient failure, never data to cache or replay.
                    var parsed = Deserialize<T>(json);
                    return (json, parsed);
                }
                catch (JsonException exception)
                {
                    if (attempt >= _options.MaxRetries)
                        throw new AodpTransientException("AODP returned malformed JSON after retries.", exception);
                    _logger.LogWarning(exception, "AODP malformed JSON on attempt {Attempt}; retrying.", attempt + 1);
                    await _time.DelayAsync(ComputeBackoff(attempt), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // The body deadline cancels only the linked token; the caller's token is
                    // still intact. Categorize the uncategorized body-read cancellation so the
                    // stale-cache fallback can act, keeping the original exception as inner.
                    throw new AodpTransientException("AODP response body read timed out.", exception);
                }
            }
        }
    }

    private TimeSpan BodyReadTimeout()
    {
        var timeout = _http.Timeout;
        return timeout > TimeSpan.Zero ? timeout : FallbackBodyReadTimeout;
    }

    private async Task<string> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        // A linked token keeps caller cancellation intact but adds a deadline that HttpClient
        // no longer enforces after ResponseHeadersRead. The deadline is reset before every
        // read so a slow-but-progressing stream is fine, while a stalled one fails instead of
        // hanging forever. Size capping, decompression and error behaviour stay unchanged.
        var timeout = BodyReadTimeout();
        // A per-read deadline alone never bounds a slow drip: each read resets it.
        // Keep the overall response deadline as a second, independent bound.
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overall.CancelAfter(_totalBodyReadTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
        if (timeout > TimeSpan.Zero) linked.CancelAfter(timeout);
        await using var stream = await content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while (true)
        {
            if (timeout > TimeSpan.Zero) linked.CancelAfter(timeout); // per-read deadline
            read = await stream.ReadAsync(chunk, linked.Token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > _options.MaxResponseBytes)
                throw new InvalidDataException($"AODP response exceeds the {_options.MaxResponseBytes} byte cap.");
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private TimeSpan ComputeBackoff(int attempt)
    {
        var ticks = _options.RetryBaseDelay.Ticks * (1L << Math.Min(attempt, 10));
        var delay = TimeSpan.FromTicks(ticks) + TimeSpan.FromMilliseconds(attempt * 13L);
        return delay > _options.MaxRetryDelay ? _options.MaxRetryDelay : delay;
    }

    private static IReadOnlyList<T> Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? [];
}
