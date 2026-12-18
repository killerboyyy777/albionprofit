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
            _server = string.IsNullOrWhiteSpace(value) ? "europe" : value.Trim();
            _baseUrl = null;
        }
    }

    /// <summary>Derived from Server; an explicit value is kept only until Server changes.</summary>
    public string BaseUrl
    {
        get => _baseUrl ??= $"https://{_server}.albion-online-data.com";
        set => _baseUrl = value;
    }

    public IReadOnlyList<string> Locations { get; set; } = DefaultLocations;

    public IReadOnlyList<int> Qualities { get; set; } = [1, 2, 3, 4, 5];

    /// <summary>AODP caps URLs at 4096 characters. Batching keeps every request below this.</summary>
    public int MaxUrlLength { get; set; } = 4096;

    public int RequestsPerMinute { get; set; } = 100;

    public int RequestsPerFiveMinutes { get; set; } = 300;

    public int MaxRetries { get; set; } = 3;

    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan PriceCacheTtl { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan OrderbookCacheTtl { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan HistoryCacheTtl { get; set; } = TimeSpan.FromHours(1);

    public string UserAgent { get; set; } = "AlbionProfit/0.1 (local market tool)";

    /// <summary>Non-compressed requests hit a much lower AODP rate limit.</summary>
    public string AcceptEncoding { get; set; } = "gzip, deflate, br";

    public static readonly IReadOnlyList<string> DefaultLocations =
    [
        "Black Market", "Bridgewatch", "Brecilien", "Caerleon",
        "Fort Sterling", "Lymhurst", "Martlock", "Thetford"
    ];
}
