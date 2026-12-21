using AlbionProfit.App.Services;

namespace AlbionProfit.App.Journal;

/// <summary>Seam for automatic trade/loot entries from the future capture handlers.</summary>
public interface IJournalFeed
{
    Task OnTradeAsync(string character, string itemId, double silver, DateTimeOffset timestamp);

    Task OnLootAsync(string character, string itemId, double value, DateTimeOffset timestamp);
}

public sealed class DeferredJournalFeed : IJournalFeed
{
    private readonly JournalService _journal;
    private readonly Func<string> _sessionId;

    /// <summary>
    /// <paramref name="sessionId"/> defaults to the active session: a store rejects an empty
    /// session id, so stamping "" made every feed call throw instead of writing an entry.
    /// </summary>
    public DeferredJournalFeed(JournalService journal, Func<string>? sessionId = null)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _sessionId = sessionId ?? (() => AppServices.Sessions?.CurrentSessionId ?? "");
    }

    public Task OnTradeAsync(string character, string itemId, double silver, DateTimeOffset timestamp) =>
        _journal.AddAsync(new JournalEntryInput("trade", timestamp, character, _sessionId(),
            itemId, 1, silver, 0, "capture trade"));

    public Task OnLootAsync(string character, string itemId, double value, DateTimeOffset timestamp) =>
        _journal.AddAsync(new JournalEntryInput("loot", timestamp, character, _sessionId(),
            itemId, 1, value, 0, "capture loot"));
}
