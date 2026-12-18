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

    public DeferredJournalFeed(JournalService journal) =>
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));

    public Task OnTradeAsync(string character, string itemId, double silver, DateTimeOffset timestamp) =>
        _journal.AddAsync(new JournalEntryInput("trade", timestamp, character, "", itemId, 1, silver, 0, "capture trade"));

    public Task OnLootAsync(string character, string itemId, double value, DateTimeOffset timestamp) =>
        _journal.AddAsync(new JournalEntryInput("loot", timestamp, character, "", itemId, 1, value, 0, "capture loot"));
}
