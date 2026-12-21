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
        // Mutate the live graph under the shared profile gate and persist a detached
        // snapshot while holding the save gate. Posting the mutation with BeginInvoke
        // used to save the old balance when serialization beat the dispatcher, two queued
        // events could both read the same balance and double-count the journal delta,
        // and a stale snapshot could overwrite a concurrent Profile-tab save.
        var changed = false;
        var delta = 0L;
        await ProfileStateAccess.SerializeSaveAsync(async () =>
        {
            var snapshot = ProfileStateAccess.UpdateAndSnapshot(_state, domainEvent.Character, character =>
            {
                if (character.WalletSilver == domainEvent.Silver) return;
                delta = domainEvent.Silver - character.WalletSilver;
                character.WalletSilver = domainEvent.Silver;
                changed = true;
            });
            if (changed && snapshot is not null)
                await _profiles.SaveCharacterAsync(snapshot).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (!changed) return;

        if (string.Equals(_tracker.CurrentCharacter, domainEvent.Character, StringComparison.Ordinal))
        {
            // A wallet change is a balance fact, not a realised trade. Booking the
            // delta as profit made spending read as a loss and would double count
            // once a trade producer also writes the matching Journal entry. Keep
            // the entry so a wallet change still writes to the journal, but give
            // it zero realised and projected silver; the new balance stays in the
            // note for audit. The character balance above remains the source of truth.
            await _journal.AddAsync(new JournalEntryInput("Wallet", domainEvent.Timestamp,
                domainEvent.Character, _tracker.CurrentSessionId, "SILVER", 1, 0, 0,
                $"capture wallet balance={domainEvent.Silver}; delta={delta}"))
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
