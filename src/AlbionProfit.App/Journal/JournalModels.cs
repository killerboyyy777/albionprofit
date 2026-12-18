using System.Globalization;

namespace AlbionProfit.App.Journal;

/// <summary>Realized trades and projected opportunities are tallied separately.</summary>
public enum ProfitBasis
{
    Realized,
    Projected
}

public enum JournalPeriod
{
    Session,
    Month,
    Year,
    All
}

public sealed record NewJournalEntry(
    DateTimeOffset Timestamp,
    string SessionId,
    string Module,
    string ItemId,
    ProfitBasis Basis,
    double Quantity,
    double Revenue,
    double Cost,
    string Note)
{
    public double Profit => Revenue - Cost;
}

public sealed record JournalEntry(
    long Id,
    DateTimeOffset Timestamp,
    string SessionId,
    string CharacterName,
    string Module,
    string ItemId,
    ProfitBasis Basis,
    double Quantity,
    double Revenue,
    double Cost,
    double Profit,
    string Note);

public sealed record JournalDetail(
    long Id,
    string GroupId,
    DateTimeOffset Timestamp,
    string CharacterId,
    string SessionId,
    string Kind,
    string ItemId,
    double Quantity,
    double RealizedSilver,
    double ProjectedSilver,
    string Notes);

public sealed record JournalEntryInput(
    string Kind,
    DateTimeOffset Timestamp,
    string CharacterId,
    string SessionId,
    string ItemId,
    double Quantity,
    double RealizedSilver,
    double ProjectedSilver,
    string Notes,
    string? GroupId = null);

public sealed record JournalSummary(
    double Realized,
    double Projected,
    int Count,
    string BestItem,
    double BestProfit);

public sealed record JournalPeriodSummary(
    JournalPeriod Period,
    string PeriodKey,
    int Entries,
    double RealizedProfit,
    double ProjectedProfit,
    double Revenue,
    double Cost)
{
    public double TotalProfit => RealizedProfit + ProjectedProfit;
}

/// <summary>One point per UTC day: cumulative profit up to the end of that day.</summary>
public sealed record TallyPoint(DateTimeOffset Day, double RealizedCumulative, double ProjectedCumulative);

public static class JournalPeriods
{
    public static string KeyFor(JournalPeriod period, DateTimeOffset timestamp, string sessionId)
    {
        var utc = timestamp.ToUniversalTime();
        return period switch
        {
            JournalPeriod.Session => sessionId,
            JournalPeriod.Month => utc.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            JournalPeriod.Year => utc.ToString("yyyy", CultureInfo.InvariantCulture),
            JournalPeriod.All => "all",
            _ => throw new ArgumentOutOfRangeException(nameof(period), period, "Unknown journal period.")
        };
    }
}
