using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound14Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task IdenticalLegsOfOneGroupRoundTripThroughCsv()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-identical-legs-{Guid.NewGuid():N}.csv");
        var group = Guid.NewGuid().ToString("N");
        try
        {
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                for (var leg = 0; leg < 2; leg++)
                    await service.AddAsync(new JournalEntryInput("trade", Now, "Alice", "s1", "T4_CLOTH",
                        1, 100, 0, "same", group));
                await service.ExportCsvAsync(path, new JournalFilter());
            }
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                Assert.Equal(2, await service.ImportCsvAsync(path));
                Assert.Equal(2, (await service.QueryAsync(new JournalFilter())).Count);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ConcatenatedExportsOfAMixedGroupImportOnlyOnce()
    {
        var source = Path.Combine(Path.GetTempPath(), $"albionprofit-concat-source-{Guid.NewGuid():N}.csv");
        var doubled = Path.Combine(Path.GetTempPath(), $"albionprofit-concat-double-{Guid.NewGuid():N}.csv");
        var group = Guid.NewGuid().ToString("N");
        try
        {
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                await service.AddAsync(new JournalEntryInput("trade", Now, "Alice", "s1", "T4_CLOTH", 1, 100, 0, "one", group));
                await service.AddAsync(new JournalEntryInput("trade", Now, "Alice", "s1", "T4_WOOD", 2, 50, 0, "two", group));
                await service.ExportCsvAsync(source, new JournalFilter());
            }

            var once = await File.ReadAllTextAsync(source);
            var header = once.Split('\n')[0] + "\n";
            var body = once.Substring(header.Length);
            await File.WriteAllTextAsync(doubled, header + body + body);

            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                Assert.Equal(2, await service.ImportCsvAsync(doubled));
                Assert.Equal(2, (await service.QueryAsync(new JournalFilter())).Count);
            }
        }
        finally
        {
            File.Delete(source);
            File.Delete(doubled);
        }
    }

    [Fact]
    public async Task LegacyBucketTotalsSurviveARestartRebuild()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-legacy-totals-{Guid.NewGuid():N}.db");
        try
        {
            JournalPeriodSummary before;
            await using (var store = new JournalStore(path))
            {
                await store.AddAsync(new NewJournalEntry(Now, "s1", "Wallet", "SILVER",
                    ProfitBasis.Realized, 1, 0, 500, "spend"));
                await store.AddAsync(new NewJournalEntry(Now, "s1", "Wallet", "SILVER",
                    ProfitBasis.Realized, 1, 100, 100, "zero profit"));
                before = await store.GetSummaryAsync(JournalPeriod.All, "all");
            }
            await using (var reopened = new JournalStore(path)) // constructor rebuilds buckets
            {
                var after = await reopened.GetSummaryAsync(JournalPeriod.All, "all");
                Assert.Equal(before.RealizedProfit, after.RealizedProfit);
                Assert.Equal(before.Revenue, after.Revenue);
                Assert.Equal(before.Cost, after.Cost);
                Assert.Equal(before.Entries, after.Entries); // zero-profit legs are not counted
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
