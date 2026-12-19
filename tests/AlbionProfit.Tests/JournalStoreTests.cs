using AlbionProfit.App.Journal;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class JournalStoreTests
{
    private static readonly DateTimeOffset December18 = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset December19 = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset November5 = new(2026, 11, 5, 10, 0, 0, TimeSpan.Zero);

    private static NewJournalEntry Entry(DateTimeOffset timestamp, string session, ProfitBasis basis,
        double revenue, double cost) =>
        new(timestamp, session, "Flipper", "T4_CLOTH", basis, 1, revenue, cost, "");

    [Fact]
    public async Task SessionMonthYearAndAllTotalsSeparateRealizedFromProjected()
    {
        await using var store = new JournalStore(":memory:");
        await store.AddAsync(Entry(December18, "s1", ProfitBasis.Realized, 1000, 800));
        await store.AddAsync(Entry(December18, "s1", ProfitBasis.Projected, 500, 400));
        await store.AddAsync(Entry(December19, "s2", ProfitBasis.Realized, 9000, 8000));
        await store.AddAsync(Entry(November5, "s3", ProfitBasis.Realized, 100, 50));

        var session = await store.GetSummaryAsync(JournalPeriod.Session, "s1");
        Assert.Equal(2, session.Entries);
        Assert.Equal(200, session.RealizedProfit);
        Assert.Equal(100, session.ProjectedProfit);
        Assert.Equal(300, session.TotalProfit);

        var month = await store.GetSummaryAsync(JournalPeriod.Month, "2026-12");
        Assert.Equal(3, month.Entries);
        Assert.Equal(1200, month.RealizedProfit);
        Assert.Equal(100, month.ProjectedProfit);

        var year = await store.GetSummaryAsync(JournalPeriod.Year, "2026");
        Assert.Equal(4, year.Entries);
        Assert.Equal(1250, year.RealizedProfit);
        Assert.Equal(100, year.ProjectedProfit);

        var all = await store.GetSummaryAsync(JournalPeriod.All, "all");
        Assert.Equal(year.Entries, all.Entries);
        Assert.Equal(year.TotalProfit, all.TotalProfit);
        // Both the write path and the startup rebuild derive revenue/cost from the
        // realized/projected silver amounts, so these match TotalProfit's components.
        Assert.Equal(1250, all.Revenue);
        Assert.Equal(100, all.Cost);
    }

    [Fact]
    public async Task RunningTallyIsCumulativePerUtcDayForBothBases()
    {
        await using var store = new JournalStore(":memory:");
        await store.AddAsync(Entry(November5, "s1", ProfitBasis.Realized, 200, 100));
        await store.AddAsync(Entry(December18, "s2", ProfitBasis.Realized, 500, 400));
        await store.AddAsync(Entry(December18, "s2", ProfitBasis.Projected, 700, 600));

        var tally = await store.GetRunningTallyAsync(JournalPeriod.All, "all");

        Assert.Equal(2, tally.Count);
        Assert.Equal(new DateTimeOffset(2026, 11, 5, 0, 0, 0, TimeSpan.Zero), tally[0].Day);
        Assert.Equal(100, tally[0].RealizedCumulative);
        Assert.Equal(0, tally[0].ProjectedCumulative);
        Assert.Equal(200, tally[1].RealizedCumulative);
        Assert.Equal(100, tally[1].ProjectedCumulative);
    }

    [Fact]
    public async Task ListsAreFilteredByPeriodAndSessionsAreOrderedLatestFirst()
    {
        await using var store = new JournalStore(":memory:");
        await store.AddAsync(Entry(December18, "s1", ProfitBasis.Realized, 1000, 800));
        await store.AddAsync(Entry(December19, "s2", ProfitBasis.Projected, 500, 400));
        await store.AddAsync(Entry(November5, "s3", ProfitBasis.Realized, 100, 50));

        Assert.Equal(2, (await store.ListAsync(JournalPeriod.Month, "2026-12")).Count);
        Assert.Single(await store.ListAsync(JournalPeriod.Session, "s1"));
        Assert.Equal(3, (await store.ListAsync(JournalPeriod.All, "all")).Count);
        Assert.Equal(["s2", "s1", "s3"], await store.ListSessionsAsync());
    }

    [Fact]
    public async Task DeleteRebuildsPeriodBuckets()
    {
        await using var store = new JournalStore(":memory:");
        var first = await store.AddAsync(Entry(December18, "s1", ProfitBasis.Realized, 1000, 800));
        await store.AddAsync(Entry(December18, "s2", ProfitBasis.Realized, 500, 400));

        Assert.True(await store.DeleteAsync(first));
        var summary = await store.GetSummaryAsync(JournalPeriod.All, "all");
        Assert.Equal(1, summary.Entries);
        Assert.Equal(100, summary.RealizedProfit);
        Assert.False(await store.DeleteAsync(first));
    }

    [Fact]
    public async Task CsvExportWritesEveryRowOfThePeriod()
    {
        await using var store = new JournalStore(":memory:");
        await store.AddAsync(new NewJournalEntry(December18, "s1", "Crafting", "T6_BOW",
            ProfitBasis.Realized, 2, 1000, 700, "sold, one"));
        await store.AddAsync(Entry(December18, "s1", ProfitBasis.Projected, 500, 400));

        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-journal-{Guid.NewGuid():N}.csv");
        try
        {
            await store.ExportCsvAsync(path, JournalPeriod.Session, "s1");
            var lines = await File.ReadAllLinesAsync(path);
            Assert.Equal(3, lines.Length);
            Assert.StartsWith("id,timestamp_utc,character,session", lines[0]);
            Assert.Contains(lines, line => line.Contains("\"sold, one\""));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task PeriodColumnsAreIndexed()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-journal-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new JournalStore(path))
            {
                await store.AddAsync(Entry(December18, "s1", ProfitBasis.Realized, 100, 80));
            }

            await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND name LIKE 'ix_journal_%'";
            var names = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            Assert.Contains("ix_journal_session_ts", names);
            Assert.Contains("ix_journal_month_basis", names);
            Assert.Contains("ix_journal_ts", names);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }
}
