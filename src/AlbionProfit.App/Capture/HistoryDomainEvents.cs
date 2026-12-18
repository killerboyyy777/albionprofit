namespace AlbionProfit.App.Capture;

public sealed record StorageChange(
    string Character,
    string SessionId,
    DateTimeOffset Timestamp,
    string Container,
    string City,
    string ItemId,
    long Delta,
    long Balance);

public sealed record GatheringRecord(
    string Character,
    string SessionId,
    DateTimeOffset Timestamp,
    string ResourceId,
    int Tier,
    int Enchantment,
    long Quantity,
    string Zone,
    double Value);
