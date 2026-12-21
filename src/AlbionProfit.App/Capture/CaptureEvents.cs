namespace AlbionProfit.App.Capture;

public sealed record CharacterDetectedEvent(
    string Name,
    string? PlayerId,
    string? GuildName,
    string Server,
    DateTimeOffset Timestamp);

public sealed record MarketOrderEvent(
    string ItemId,
    string City,
    int Quality,
    long SellPrice,
    long SellAmount,
    long BuyPrice,
    long BuyAmount,
    DateTimeOffset Timestamp,
    string Character,
    long Id = 0,
    DateTimeOffset? Expires = null)
{
    /// <summary>
    /// AODP identifies an order by its numeric auction id. A recorded packet can
    /// genuinely omit that id; in that case a stable synthetic id is derived from
    /// the capture timestamp (Unix seconds), item id, city and best price with
    /// 64-bit FNV-1a, so the same order observed again hashes to the same value.
    /// The sign bit is cleared so the result is always a positive long.
    /// </summary>
    public static long DeriveId(DateTimeOffset timestamp, string itemId, string city, long price)
    {
        var input = $"{timestamp.ToUnixTimeSeconds()}|{itemId}|{city}|{price}";
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;
        unchecked
        {
            foreach (var character in input)
            {
                hash ^= character;
                hash *= prime;
            }
        }
        return (long)(hash & 0x7FFF_FFFF_FFFF_FFFFUL);
    }

    /// <summary>The real auction id when present, otherwise the stable derived id.</summary>
    public long EffectiveId =>
        Id > 0 ? Id : DeriveId(Timestamp, ItemId, City, Math.Max(SellPrice, BuyPrice));
}

public sealed record WalletChangedEvent(string Character, long Silver, DateTimeOffset Timestamp);

public sealed record CaptureStatusEvent(
    bool GameDataDetected,
    string Server,
    string Character,
    bool IsRunning,
    string Provider);
