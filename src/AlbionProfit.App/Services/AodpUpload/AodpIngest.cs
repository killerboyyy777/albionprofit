using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlbionProfit.App.Capture;

namespace AlbionProfit.App.Services.AodpUpload;

/// <summary>
/// Production AODP ingester using the documented proof-of-work HTTP path:
/// GET /pow returns {key, wanted}; solve a SHA-256 challenge; POST a form to
/// /pow/&lt;topic&gt; with key, solution, serverid, natsmsg and identifier.
/// No extra NuGet package is needed.
/// </summary>
public sealed class AodpIngest : IAodpIngest
{
    // Documented at albion-online-data.com/developer. The official client treats
    // "https+pow://albion-online-data.com" as the HTTPS host below; its regional
    // placeholder may be swapped for pow.europe.albion-online-data.com, but the
    // endpoint used here is the documented one.
    public const string BaseUrl = "https://albion-online-data.com";

    // Europe server id = 3, sourced from ao-data/albiondata-client,
    // client/albion_state.go GetServer(): the 193.169.238.* EU game-server IP
    // range sets AODataServerID = 3 (west = 1, east = 2).
    public const string EuropeServerId = "3";

    // A malformed "wanted" must not spin the CPU forever; the client's own
    // difficulty is small, so this is a generous safety ceiling.
    private const int MaxPowAttempts = 2_000_000;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;

    /// <summary>Allows an injected HttpClient (tests / custom timeout). Default timeout is 30 s.</summary>
    public AodpIngest(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task PublishAsync(string topic, string json, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(json);

        var pow = await GetPowAsync(cancellationToken).ConfigureAwait(false);
        // Solving is CPU-bound; keep it off the async pump thread and honour cancellation.
        var solution = await Task.Run(() => SolvePow(pow, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        // "identifier" is a random per-upload correlation token required by the
        // documented protocol, not a character or account identity.
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["key"] = pow.Key,
            ["solution"] = solution,
            ["serverid"] = EuropeServerId,
            ["natsmsg"] = json,
            ["identifier"] = Guid.NewGuid().ToString("N")
        });

        using var response = await _http
            .PostAsync($"{BaseUrl}/pow/{topic}", form, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // A non-2xx POST is a failed batch, not a published one. Throw so the
            // uploader can account for it in FailedCount instead of PublishedCount.
            var message = $"AODP ingest {topic} returned {(int)response.StatusCode}; batch dropped.";
            CaptureLog.WriteWarn(typeof(AodpIngest), message);
            throw new HttpRequestException(message);
        }
    }

    private async Task<PowChallenge> GetPowAsync(CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync($"{BaseUrl}/pow", cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GET {BaseUrl}/pow returned {(int)response.StatusCode}.");

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var pow = JsonSerializer.Deserialize<PowChallenge>(body, Json)
            ?? throw new InvalidOperationException("AODP /pow returned an empty challenge.");
        if (string.IsNullOrWhiteSpace(pow.Key) || string.IsNullOrWhiteSpace(pow.Wanted))
            throw new InvalidOperationException("AODP /pow returned an incomplete challenge.");
        return pow;
    }

    /// <summary>
    /// Mirrors client/uploader_http_pow.go solvePow: try random 16-byte hex values
    /// in "aod^&lt;hex&gt;^&lt;key&gt;", SHA-256 the challenge, then compare the
    /// leading bits of the HEX STRING's ASCII bytes (MSB-first) with "wanted".
    /// </summary>
    private static string SolvePow(PowChallenge pow, CancellationToken cancellationToken)
    {
        var wanted = pow.Wanted;
        var wantedLength = wanted.Length;
        var random = new byte[16];

        for (var attempt = 0; attempt < MaxPowAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RandomNumberGenerator.Fill(random);
            var solution = Convert.ToHexString(random).ToLowerInvariant();
            var challenge = "aod^" + solution + "^" + pow.Key;
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(challenge));
            var hex = Convert.ToHexString(digest).ToLowerInvariant();

            var bits = new StringBuilder(wantedLength);
            for (var index = 0; index < hex.Length && bits.Length < wantedLength; index++)
            {
                var character = (byte)hex[index];
                for (var shift = 7; shift >= 0 && bits.Length < wantedLength; shift--)
                    bits.Append(((character >> shift) & 1) == 1 ? '1' : '0');
            }

            if (string.Equals(bits.ToString(), wanted, StringComparison.Ordinal))
                return solution;
        }

        throw new InvalidOperationException("Could not solve AODP proof of work within the attempt limit.");
    }

    private sealed class PowChallenge
    {
        [JsonPropertyName("key")]
        public string Key { get; set; } = "";

        [JsonPropertyName("wanted")]
        public string Wanted { get; set; } = "";
    }
}
