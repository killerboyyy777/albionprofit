using AlbionProfit.App.Common;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;

namespace AlbionProfit.App.Capture;

/// <summary>Storage deltas are stamped, persisted and mirrored into materials on hand for doability.</summary>
public sealed class StorageEventHandler
{
    private readonly HistoryStore _store;
    private readonly ProfileStore _profiles;
    private readonly ProfileState _state;
    private readonly CharacterSessionTracker _sessions;

    public StorageEventHandler(HistoryStore store, ProfileStore profiles, ProfileState state,
        CharacterSessionTracker sessions)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
    }

    public async Task<StorageChange?> HandleAsync(StorageChange change, CancellationToken cancellationToken = default)
    {
        var stamped = change with
        {
            Character = _sessions.CurrentCharacter,
            SessionId = _sessions.CurrentSessionId,
            Balance = await _store.GetBalanceAsync(_sessions.CurrentCharacter, change.ItemId, cancellationToken)
                .ConfigureAwait(false) + change.Delta
        };
        await _store.AddStorageAsync(stamped, cancellationToken).ConfigureAwait(false);

        var character = _state.Characters.FirstOrDefault(c =>
            string.Equals(c.Name, stamped.Character, StringComparison.Ordinal));
        if (character is not null)
        {
            // Non-blocking marshal: the storage handler runs on the single capture
            // pump, so waiting on the UI thread here would stall queued captures.
            UiDispatch.BeginInvoke(() =>
                character.MaterialsOnHand[stamped.ItemId] = Math.Max(0, stamped.Balance));
            await _profiles.SaveCharacterAsync(character, cancellationToken).ConfigureAwait(false);
        }
        return stamped;
    }
}

/// <summary>Gathering records are stamped, valued from AODP prices and fed to the Journal.</summary>
public sealed class GatheringEventHandler
{
    private readonly HistoryStore _store;
    private readonly JournalService _journal;
    private readonly CharacterSessionTracker _sessions;
    private readonly Func<string, Task<double>> _price;

    public GatheringEventHandler(HistoryStore store, JournalService journal, CharacterSessionTracker sessions,
        Func<string, Task<double>> price)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _price = price ?? throw new ArgumentNullException(nameof(price));
    }

    public async Task<GatheringRecord> HandleAsync(GatheringRecord record, CancellationToken cancellationToken = default)
    {
        var stamped = record with
        {
            Character = _sessions.CurrentCharacter,
            SessionId = _sessions.CurrentSessionId,
            Value = record.Value > 0 ? record.Value : await _price(record.ResourceId).ConfigureAwait(false) * record.Quantity
        };
        await _store.AddGatheringAsync(stamped, cancellationToken).ConfigureAwait(false);
        await _journal.AddAsync(new JournalEntryInput("gathering", stamped.Timestamp, stamped.Character,
            stamped.SessionId, stamped.ResourceId, stamped.Quantity, stamped.Value, 0,
            $"gathered in {stamped.Zone}"), cancellationToken).ConfigureAwait(false);
        return stamped;
    }
}
