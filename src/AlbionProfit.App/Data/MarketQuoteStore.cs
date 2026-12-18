namespace AlbionProfit.App.Data;

public sealed record MarketNormal(string Server, string ItemId, int Quality, long Normal, double Volume7d, DateTimeOffset ComputedUtc);

public enum QuoteSource
{
    Rest,
    Live
}

/// <summary>One item/location/quality observation. Live orders carry their own freshness.</summary>
public sealed record MarketQuote(
    string Server,
    string ItemId,
    string Location,
    int Quality,
    long SellPriceMin,
    DateTimeOffset? SellPriceMinAt,
    long BuyPriceMax,
    DateTimeOffset? BuyPriceMaxAt,
    DateTimeOffset ObservedUtc,
    QuoteSource Source,
    long FreshUntilMs,
    string CharacterName = "")
{
    public string Key => KeyFor(ItemId, Location, Quality);

    public static string KeyFor(string itemId, string location, int quality) => $"{itemId}|{location}|{quality}";
}

/// <summary>Where normalized quotes and their freshness index live.</summary>
public interface IMarketQuoteStore
{
    Task UpsertQuotesAsync(IEnumerable<MarketQuote> quotes, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MarketQuote>> GetQuotesAsync(
        string server,
        IReadOnlyList<string> itemIds,
        IReadOnlyList<string> locations,
        IReadOnlyList<int> qualities,
        CancellationToken cancellationToken = default);

    /// <summary>Keys marked fresh by a live observation; REST must skip these.</summary>
    /// <summary>Writes REST quotes unless a live key became fresh after the fetch started.</summary>
    Task UpsertRestQuotesAsync(IEnumerable<MarketQuote> quotes, long nowMs, CancellationToken cancellationToken = default);

    Task<HashSet<string>> GetFreshKeysAsync(string server, long nowMs, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, MarketNormal>> GetNormalsAsync(string server, CancellationToken cancellationToken = default);

    Task SetNormalsAsync(string server, IEnumerable<MarketNormal> normals, CancellationToken cancellationToken = default);

    Task<DateTimeOffset?> GetLastRefreshAsync(string server, string kind, CancellationToken cancellationToken = default);

    Task SetLastRefreshAsync(string server, string kind, DateTimeOffset at, CancellationToken cancellationToken = default);
}
