using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class JournalServiceTests
{
    private static (JournalService Service, JournalStore Store) NewService(string path)
    {
        Directory.CreateDirectory(path);
        var store = new JournalStore(Path.Combine(path, "journal.db"));
        return (new JournalService(store), store);
    }

    private static JournalEntryInput Entry(DateTimeOffset when, string character, double realized,
        double projected = 0, string item = "T4_CLOTH", string kind = "trade", string session = "s1") =>
        new(kind, when, character, session, item, 1, realized, projected, "note");

    [Fact]
    public async Task MonthAndYearBoundariesBucketCorrectly()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-journal-{Guid.NewGuid():N}");
        try
        {
            var (journal, store) = NewService(root);
            await using (store)
            {
                await journal.AddAsync(Entry(new DateTimeOffset(2026, 12, 31, 23, 59, 0, TimeSpan.Zero), "Alice", 100));
                await journal.AddAsync(Entry(new DateTimeOffset(2027, 1, 1, 0, 1, 0, TimeSpan.Zero), "Alice", 200));

                var december = await journal.QueryAsync(new JournalFilter(JournalPeriod.Month, "2026-12"));
                var january = await journal.QueryAsync(new JournalFilter(JournalPeriod.Month, "2027-01"));
                var year26 = await journal.QueryAsync(new JournalFilter(JournalPeriod.Year, "2026"));
                var year27 = await journal.QueryAsync(new JournalFilter(JournalPeriod.Year, "2027"));

                Assert.Equal(100, december.Sum(entry => entry.RealizedSilver));
                Assert.Equal(200, january.Sum(entry => entry.RealizedSilver));
                Assert.Single(year26);
                Assert.Single(year27);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PerCharacterAndCombinedAggregatesStaySeparate()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-journal-{Guid.NewGuid():N}");
        try
        {
            var (journal, store) = NewService(root);
            await using (store)
            {
                await journal.AddAsync(Entry(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero), "Alice", 100, 50));
                await journal.AddAsync(Entry(new DateTimeOffset(2026, 12, 18, 11, 0, 0, TimeSpan.Zero), "Bob", 300, 70));

                var alice = await journal.SummaryAsync(new JournalFilter(Character: "Alice"));
                var bob = await journal.SummaryAsync(new JournalFilter(Character: "Bob"));
                var combined = await journal.SummaryAsync(new JournalFilter());

                Assert.Equal(100, alice.Realized);
                Assert.Equal(50, alice.Projected);
                Assert.Equal(300, bob.Realized);
                Assert.Equal(400, combined.Realized);
                Assert.Equal(120, combined.Projected);
                Assert.Equal(2, combined.Count);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CsvExportImportRoundTripsEntriesAndNotes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-journal-{Guid.NewGuid():N}");
        try
        {
            var (journal, store) = NewService(root);
            var group = Guid.NewGuid().ToString("N");
            await using (store)
            {
                await journal.AddAsync(Entry(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero),
                    "Alice", 125.5, 25.25, "T5_BOW", "craft") with { GroupId = group });
                await journal.AddAsync(new JournalEntryInput("manual",
                    new DateTimeOffset(2026, 12, 18, 11, 0, 0, TimeSpan.Zero),
                    "Alice", "s1", "T4_CLOTH", 2, -40, 0, "sold, one"));

                var path = Path.Combine(root, "journal.csv");
                await journal.ExportCsvAsync(path, new JournalFilter());
                var (imported, importStore) = NewService(Path.Combine(root, "import"));
                await using (importStore)
                {
                    var count = await imported.ImportCsvAsync(path);
                    var combined = await imported.SummaryAsync(new JournalFilter());
                    Assert.Equal(2, count);
                    Assert.Equal(85.5, combined.Realized, 6);
                    Assert.Equal(25.25, combined.Projected, 6);
                }
                Assert.Contains("sold, one", await File.ReadAllTextAsync(path));
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ManualEntriesCanBeEditedAndDeletedByGroup()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-journal-{Guid.NewGuid():N}");
        try
        {
            var (journal, store) = NewService(root);
            var group = Guid.NewGuid().ToString("N");
            await using (store)
            {
                await journal.AddAsync(Entry(DateTimeOffset.UtcNow, "Alice", 100) with { GroupId = group });
                var row = Assert.Single(await journal.QueryAsync(new JournalFilter()));

                Assert.True(await journal.UpdateAsync(row.Id,
                    Entry(row.Timestamp, "Alice", 250) with { GroupId = group }));
                Assert.Equal(250, (await journal.SummaryAsync(new JournalFilter())).Realized);
                Assert.Equal(1, await journal.DeleteAsync(group));
                Assert.Equal(0, (await journal.SummaryAsync(new JournalFilter())).Count);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
