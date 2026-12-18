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
    string Character);

public sealed record WalletChangedEvent(string Character, long Silver, DateTimeOffset Timestamp);

public sealed record CaptureStatusEvent(
    bool GameDataDetected,
    string Server,
    string Character,
    bool IsRunning,
    string Provider);
