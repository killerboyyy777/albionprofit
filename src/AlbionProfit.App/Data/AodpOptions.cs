using System.Text.RegularExpressions;

namespace AlbionProfit.App.Data;

/// <summary>Access configuration. Europe is the default; change BaseUrl for another server.</summary>
public sealed class AodpOptions
{
    private string _server = "europe";
    private string? _baseUrl;

    /// <summary>Setting the server updates BaseUrl unless an explicit override was supplied.</summary>
    public string Server
    {
        get => _server;
        set
        {
            _server = IsValidServer(value) ? value!.Trim().ToLowerInvariant() : "europe";
            _baseUrl = null;
        }
    }

    /// <summary>Only a bare host label is accepted; a slash or dot cannot redirect the URL.</summary>
    public static bool IsValidServer(string? server) =>
        !string.IsNullOrWhiteSpace(server)
        && Regex.IsMatch(server.Trim(), "^[a-z0-9-]{1,32}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Derived from Server; an explicit value is kept only until Server changes.</summary>
    public string BaseUrl
    {
        get
        {
            if (_baseUrl is not null) return _baseUrl;
            if (!IsValidServer(_server)) throw new InvalidOperationException("The AODP server name is not a valid host label.");
            return _baseUrl = $"https://{_server!.ToLowerInvariant()}.albion-online-data.com";
        }
        set => _baseUrl = value;
    }

    public IReadOnlyList<string> Locations { get; set; } = DefaultLocations;

    public IReadOnlyList<int> Qualities { get; set; } = [1, 2, 3, 4, 5];

    /// <summary>AODP caps URLs at 4096 characters. Batching keeps every request below this.</summary>
    public int MaxUrlLength { get; set; } = 4096;

    /// <summary>Upper bound on a single JSON response body.</summary>
    public long MaxResponseBytes { get; set; } = 32L * 1024 * 1024;

    /// <summary>Overall body deadline, independent of the per-read timeout.</summary>
    public TimeSpan TotalBodyReadTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Upper bound on Retry-After / RateLimit-Reset pauses.</summary>
    public TimeSpan MaxRetryPause { get; set; } = TimeSpan.FromSeconds(60);

    public int RequestsPerMinute { get; set; } = 100;

    public int RequestsPerFiveMinutes { get; set; } = 300;

    public int MaxRetries { get; set; } = 3;

    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan PriceCacheTtl { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan OrderbookCacheTtl { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan HistoryCacheTtl { get; set; } = TimeSpan.FromHours(1);

    public TimeSpan GoldCacheTtl { get; set; } = TimeSpan.FromMinutes(5);

    public string UserAgent { get; set; } = "AlbionProfit/0.1 (local market tool)";

    /// <summary>Non-compressed requests hit a much lower AODP rate limit.</summary>
    public string AcceptEncoding { get; set; } = "gzip, deflate, br";

    public static readonly IReadOnlyList<string> DefaultLocations =
    [
        "Black Market", "Bridgewatch", "Brecilien", "Caerleon",
        "Fort Sterling", "Lymhurst", "Martlock", "Thetford"
    ];
}
