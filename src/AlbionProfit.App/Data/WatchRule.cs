namespace AlbionProfit.App.Data;

public sealed record WatchRule(
    string Character,
    string ItemId,
    int Quality,
    string City,
    long MaxBuyPrice,
    double MinMarginPercent);
