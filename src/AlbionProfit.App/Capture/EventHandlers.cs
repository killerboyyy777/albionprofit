using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;

namespace AlbionProfit.App.Capture;

/// <summary>Stamps parsed trades with the active character/session, stores them and feeds the Journal.</summary>
public sealed class TradeEventHandler
{
    private readonly EventStore _store;
    private readonly JournalService _journal;
    private readonly CharacterSessionTracker _sessions;
    private readonly ActualTradeStore? _actuals;

    public TradeEventHandler(EventStore store, JournalService journal, CharacterSessionTracker sessions,
        ActualTradeStore? actuals = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _actuals = actuals;
    }

    public async Task HandleAsync(TradeEvent trade)
    {
        var stamped = trade with
        {
            Character = _sessions.CurrentCharacter,
            SessionId = _sessions.CurrentSessionId
        };
        await _store.AddTradeAsync(stamped).ConfigureAwait(false);

        // Use floating point for the aggregate: long*long can wrap on hostile packets.
        var gross = (double)stamped.PricePerUnit * stamped.Quantity;
        var net = gross - stamped.Tax;
        var realized = string.Equals(stamped.Kind, "purchase", StringComparison.Ordinal) ? -net : net;
        await _journal.AddAsync(new JournalEntryInput("trade", stamped.Timestamp, stamped.Character,
            stamped.SessionId, stamped.ItemId, stamped.Quantity, realized, 0,
            $"{stamped.Kind}{(stamped.MailId.Length > 0 ? $" mail {stamped.MailId}" : "")}"))
            .ConfigureAwait(false);

        // Captured trades with a known direction become the actual cost basis.
        if (_actuals is not null && stamped.Kind is "purchase" or "sale")
            await _actuals.AddAsync(new ActualTrade(0, stamped.Timestamp, stamped.Character,
                stamped.ItemId, stamped.Kind == "purchase" ? "buy" : "sell", stamped.Quantity,
                stamped.PricePerUnit, "", AlbionProfit.App.Calc.MarketChannel.Instant, "captured"))
                .ConfigureAwait(false);
    }
}

/// <summary>Loot events: 120 s dedup, AODP valuation, character stamping and Journal feed.</summary>
public sealed class LootEventHandler
{
    private readonly EventStore _store;
    private readonly JournalService _journal;
    private readonly CharacterSessionTracker _sessions;
    private readonly Func<string, Task<double>> _price;

    public LootEventHandler(EventStore store, JournalService journal, CharacterSessionTracker sessions,
        Func<string, Task<double>> price)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _price = price ?? throw new ArgumentNullException(nameof(price));
    }

    public async Task<LootEvent?> HandleAsync(LootEvent loot, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var stamped = loot with
        {
            Character = _sessions.CurrentCharacter,
            SessionId = _sessions.CurrentSessionId,
            Timestamp = now ?? loot.Timestamp,
            Value = loot.Value > 0 ? loot.Value : await _price(loot.ItemId).ConfigureAwait(false) * loot.Quantity
        };
        var fingerprint = LootEventParser.Fingerprint(stamped);
        if (!await _store.AddLootAsync(stamped, fingerprint).ConfigureAwait(false)) return null;

        await _journal.AddAsync(new JournalEntryInput("loot", stamped.Timestamp, stamped.Character,
            stamped.SessionId, stamped.ItemId, stamped.Quantity, stamped.Value, 0,
            $"looted from {stamped.VictimName} by {stamped.LooterName}"))
            .ConfigureAwait(false);
        return stamped;
    }
}
