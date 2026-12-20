using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Regression tests for the CSV import hardening sweep.</summary>
public sealed class JournalCsvFreshSweepTests
{
    private const string Header =
        "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";

    private static string WriteCsv(IEnumerable<string> lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-csv-sweep-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static string Row(string group, string when, string qty, string realized, string projected, string note) =>
        $"{group},{when},Alice,s1,trade,T4_CLOTH,{qty},{realized},{projected},{note}";

    [Fact]
    public async Task NonFiniteNumbersAreRejectedWithoutCorruptingSummaryOrLeavingPartialWrites()
    {
        var path = WriteCsv([
            Header,
            Row("g1", "2026-12-19T12:34:56.789Z", "1", "100", "0", "good one"),
            Row("g2", "2026-12-19T12:35:56.789Z", "1", "NaN", "0", "nan realized"),
            Row("g3", "2026-12-19T12:36:56.789Z", "1", "1e999", "0", "overflow realized"),
            Row("g4", "2026-12-19T12:37:56.789Z", "1", "Infinity", "0", "infinity realized"),
            Row("g5", "2026-12-19T12:38:56.789Z", "NaN", "50", "0", "nan quantity"),
            Row("g6", "2026-12-19T12:39:56.789Z", "1", "50", "NaN", "nan projected"),
            Row("g7", "2026-12-19T12:40:56.789Z", "1", "200", "0", "good two"),
        ]);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);

            var imported = await service.ImportCsvAsync(path);

            Assert.Equal(2, imported);
            var summary = await service.SummaryAsync(new JournalFilter());
            Assert.Equal(2, summary.Count);
            Assert.Equal(300d, summary.Realized);
            Assert.True(double.IsFinite(summary.Realized));
            Assert.True(double.IsFinite(summary.Projected));
            Assert.True(double.IsFinite(summary.BestProfit));

            var rows = await service.QueryAsync(new JournalFilter());
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.True(double.IsFinite(row.Quantity));
                Assert.True(double.IsFinite(row.RealizedSilver));
                Assert.True(double.IsFinite(row.ProjectedSilver));
            });
            // The good row after the bad rows was still written: no partial import.
            Assert.Contains(rows, row => row.Notes == "good two");
            Assert.DoesNotContain(rows,
                row => row.Notes.Contains("nan", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task HeaderlessFileKeepsItsFirstRow()
    {
        var path = WriteCsv([
            Row("h1", "2026-12-19T12:34:56.789Z", "1", "100", "0", "first is data"),
        ]);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);

            Assert.Equal(1, await service.ImportCsvAsync(path));
            var row = Assert.Single(await service.QueryAsync(new JournalFilter()));
            Assert.Equal("first is data", row.Notes);
            Assert.Equal(100d, row.RealizedSilver);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ExtraUnquotedCommaColumnsArePreservedInTheNote()
    {
        var path = WriteCsv([
            Header,
            Row("ex1", "2026-12-19T12:34:56.789Z", "1", "100", "0", "bought,sold,one"),
            Row("ex2", "2026-12-19T12:35:56.789Z", "1", "25", "0", "'=SUM(A1),keep"),
        ]);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);

            Assert.Equal(2, await service.ImportCsvAsync(path));
            var notes = (await service.QueryAsync(new JournalFilter()))
                .Select(row => row.Notes).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("bought,sold,one", notes);
            // The formula-injection prefix is still unescaped after rejoining the note.
            Assert.Contains("=SUM(A1),keep", notes);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
