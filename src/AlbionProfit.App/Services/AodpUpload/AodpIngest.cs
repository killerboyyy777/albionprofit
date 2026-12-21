using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Data;

namespace AlbionProfit.App.Services.AodpUpload;

/// <summary>
/// Production AODP ingester using the documented proof-of-work HTTP path:
/// GET /pow returns {key, wanted}; solve a SHA-256 challenge; POST a form to
/// /pow/&lt;topic&gt; with key, solution, serverid, natsmsg and identifier.
/// No extra NuGet package is needed.
/// </summary>
public sealed class AodpIngest : IAodpIngest
{
    // The proof-of-work endpoints live on the regional PoW host, not on the
    // website host. GET https://albion-online-data.com/pow redirects to www and
    // returns 500; the official EU PoW host answers 200 with {wanted,key}.
    public const string BaseUrl = "https://pow.europe.albion-online-data.com";

    // serverid is derived from AodpOptions.Server (GetServer() in the official
    // albiondata-client): west/Americas = 1, east/Asia = 2, Europe = 3.
    public const string AmericasServerId = "1";
    public const string AsiaServerId = "2";
    public const string EuropeServerId = "3";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly string _serverId;

    /// <summary>
    /// Allows an injected HttpClient (tests / custom timeout) and an optional
    /// <see cref="AodpOptions"/> whose Server selects the AODP serverid. When no
    /// options are supplied the default (Europe) server id is used.
    /// </summary>
    public AodpIngest(HttpClient? http = null, AodpOptions? options = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _serverId = ServerIdFor(options?.Server);
    }

    /// <summary>Maps the configured server label to the numeric AODP serverid.</summary>
    public static string ServerIdFor(string? server) => server?.Trim().ToLowerInvariant() switch
    {
        "west" or "americas" or "america" => AmericasServerId,
        "east" or "asia" => AsiaServerId,
        _ => EuropeServerId
    };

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
            ["serverid"] = _serverId,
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
    /// Like the official client there is no attempt cap: a malformed "wanted" is
    /// bounded only by cancellation, which is checked on every attempt.
    /// </summary>
    private static string SolvePow(PowChallenge pow, CancellationToken cancellationToken)
    {
        var wanted = pow.Wanted;
        var wantedLength = wanted.Length;
        var random = new byte[16];

        while (true)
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
    }

    private sealed class PowChallenge
    {
        [JsonPropertyName("key")]
        public string Key { get; set; } = "";

        [JsonPropertyName("wanted")]
        public string Wanted { get; set; } = "";
    }
}
