namespace AlbionProfit.App.Capture;

public sealed record TradeEvent(
    string Character,
    string SessionId,
    DateTimeOffset Timestamp,
    string Kind,
    string ItemId,
    long Quantity,
    long PricePerUnit,
    long Tax,
    string MailId = "");

public sealed record LootEvent(
    string Character,
    string SessionId,
    DateTimeOffset Timestamp,
    string ItemId,
    long Quantity,
    string LooterName,
    string LooterGuild,
    string LooterAlliance,
    string VictimName,
    string VictimGuild,
    string VictimAlliance,
    bool IsGroupLoot,
    double Value);
