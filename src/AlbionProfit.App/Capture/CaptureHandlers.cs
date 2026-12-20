using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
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
/// <summary>Capture silver events update the active wallet and the journal in one step.</summary>
public sealed class WalletHandler
{
    private readonly ProfileStore _profiles;
    private readonly ProfileState _state;
    private readonly JournalService _journal;
    private readonly CharacterSessionTracker _tracker;

    public WalletHandler(ProfileStore profiles, ProfileState state, JournalService journal,
        CharacterSessionTracker tracker)
    {
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
    }

    public async Task HandleAsync(WalletChangedEvent domainEvent)
    {
        // Mutate the live graph AppServices/ProfileViewModel already hold, not a
        // detached copy, so the header wallet and doability see captured silver.
        var character = _state.Characters.FirstOrDefault(c =>
            string.Equals(c.Name, domainEvent.Character, StringComparison.Ordinal));
        if (character is null || character.WalletSilver == domainEvent.Silver) return;

        var delta = domainEvent.Silver - character.WalletSilver;
        // The live graph is bound to WPF controls, but this runs on the single capture
        // pump: marshal the property mutation without waiting on the UI thread.
        UiDispatch.BeginInvoke(() => character.WalletSilver = domainEvent.Silver);
        await _profiles.SaveCharacterAsync(character).ConfigureAwait(false);

        if (string.Equals(_tracker.CurrentCharacter, domainEvent.Character, StringComparison.Ordinal))
        {
            await _journal.AddAsync(new JournalEntryInput("Wallet", domainEvent.Timestamp,
                domainEvent.Character, _tracker.CurrentSessionId, "SILVER", 1, delta, 0, "capture wallet"))
                .ConfigureAwait(false);
        }
    }
}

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
