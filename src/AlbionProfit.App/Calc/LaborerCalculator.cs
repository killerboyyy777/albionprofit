namespace AlbionProfit.App.Calc;

public sealed record LaborerInput(
    string BranchId,
    int Tier,
    double ResourcesPerDay,
    int LaborersPerHouse,
    int Houses,
    double DailyUpkeepPerLaborer,
    string City);

public sealed record LaborerResult(
    string BranchId,
    int Tier,
    double FamePerResource,
    double DailyFame,
    int BooksPerDay,
    double EmptyPrice,
    double FullPrice,
    double ProfitPerLaborer,
    double ProfitPerHouse,
    double TotalProfit,
    bool PricesKnown);

/// <summary>Expected filled journals per day and the empty/full spread, per laborer and per house.</summary>
public static class LaborerCalculator
{
    public static LaborerResult Calculate(LaborerInput input, CraftCatalog data)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(data);

        data.FamePerResource.TryGetValue(input.Tier, out var famePerResource);
        var dailyFame = Math.Max(0, input.ResourcesPerDay) * famePerResource;
        data.JournalTiers.TryGetValue(input.Tier, out var journalTier);
        var cap = journalTier?.Cap ?? 0;
        var books = cap > 0 ? (int)Math.Floor(dailyFame / cap) : 0;

        var emptyId = $"T{input.Tier}_JOURNAL_{input.BranchId}_EMPTY";
        var fullId = $"T{input.Tier}_JOURNAL_{input.BranchId}_FULL";
        var empty = Price(data, emptyId, input.City, journalTier?.Npc ?? 0);
        var full = Price(data, fullId, input.City, 0);
        var known = full > 0;
        var journalProfit = known ? books * (full - empty) : 0;
        var perLaborer = journalProfit - Math.Max(0, input.DailyUpkeepPerLaborer);
        var perHouse = perLaborer * Math.Max(0, input.LaborersPerHouse);
        var houses = Math.Max(0, input.Houses);

        return new LaborerResult(input.BranchId, input.Tier, famePerResource, dailyFame, books,
            empty, full, perLaborer, perHouse, perHouse * houses, known);
    }

    private static double Price(CraftCatalog data, string id, string city, double fallback)
    {
        if (data.JournalByCity.TryGetValue(id, out var byCity)
            && byCity.TryGetValue(city, out var price)) return price;
        return data.JournalMin.GetValueOrDefault(id, fallback);
    }
}
