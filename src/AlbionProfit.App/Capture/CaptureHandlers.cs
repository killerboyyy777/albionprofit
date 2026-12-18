using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;

namespace AlbionProfit.App.Capture;

/// <summary>A detected in-game character switches the active session, winning over a manual pin.</summary>
public sealed class CharacterDetectionHandler
{
    private readonly CharacterSessionTracker _tracker;

    public CharacterDetectionHandler(CharacterSessionTracker tracker) =>
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));

    public Task HandleAsync(CharacterDetectedEvent domainEvent) =>
        _tracker.DetectedChangeAsync(domainEvent.Name);
}

/// <summary>Live standing orders feed the freshness index; the live row wins over REST.</summary>
public sealed class MarketOrderHandler
{
    private readonly SnapshotService _snapshots;

    public MarketOrderHandler(SnapshotService snapshots) =>
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));

    public Task HandleAsync(MarketOrderEvent domainEvent) =>
        _snapshots.ObserveLiveOrderAsync(
            domainEvent.ItemId,
            domainEvent.City,
            domainEvent.Quality,
            domainEvent.SellPrice,
            domainEvent.BuyPrice,
            domainEvent.Timestamp,
            default,
            domainEvent.Character);
}
