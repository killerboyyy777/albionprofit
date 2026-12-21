using System.Globalization;

using AlbionProfit.App.Journal;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Minimal counterexamples for journal findings 9-12: the running tally's
/// projected-only row, the de-DE CSV round-trip, the session-marker-like group id and
/// group-id whitespace on import.</summary>
public sealed class PropertyJournalTests
{
    private const string Header =
        "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";

    private static string WriteCsv(IEnumerable<string> lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-property-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    // Finding 9: a detailed row is stored with basis='Realized' and profit=realized, so
    // branching on basis/profit loses its projected silver entirely.
    [Fact]
    public async Task Finding9_RunningTallyCountsProjectedOnlyDetailedRow()
    {
        await using var store = new JournalStore(":memory:");
        var service = new JournalService(store);
        Assert.Equal(1, await service.AddAsync(new JournalEntryInput(
            "trade", new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero),
            "Alice", "s1", "T4_CLOTH", 1, 0, 100, "projected only", "g1")));

        var tally = await store.GetRunningTallyAsync(JournalPeriod.All, "all");
        var point = Assert.Single(tally);
        Assert.Equal(0, point.RealizedCumulative);
        Assert.Equal(100, point.ProjectedCumulative);
    }

    // Finding 10: export is invariant "R"; importing that same file under de-DE must not
    // reinterpret '.' as a thousands grouping (15 / 12345 / -25).
    [Fact]
    public async Task Finding10_DeDeRoundTripPreservesInvariantNumbers()
    {
        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-property-{Guid.NewGuid():N}.csv");
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            await using (var sourceStore = new JournalStore(":memory:"))
            {
                var source = new JournalService(sourceStore);
                Assert.Equal(1, await source.AddAsync(new JournalEntryInput(
                    "trade", new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero),
                    "Alice", "s1", "T4_CLOTH", 1.5, 1234.5, -0.25, "note", "g1")));
                Assert.Equal(1, await source.ExportCsvAsync(path, new JournalFilter()));
            }
            Assert.Contains("1234.5", File.ReadAllText(path), StringComparison.Ordinal);

            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");
            await using (var destinationStore = new JournalStore(":memory:"))
            {
                var destination = new JournalService(destinationStore);
                var result = await destination.ImportCsvResultAsync(path);
                Assert.Equal(1, result.Imported);
                Assert.Equal(0, result.Skipped);
                var row = Assert.Single(await destination.QueryAsync(new JournalFilter()));
                Assert.Equal(1.5, row.Quantity);
                Assert.Equal(1234.5, row.RealizedSilver);
                Assert.Equal(-0.25, row.ProjectedSilver);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
            if (File.Exists(path)) File.Delete(path);
        }
    }

    // Finding 11: only the exact session-section marker switches import modes; a group
    // id that merely starts with the marker prefix is an ordinary data row.
    [Fact]
    public async Task Finding11_GroupIdStartingWithSessionMarkerIsImported()
    {
        var path = WriteCsv([
            Header,
            "\"#journal_sessions:evil\",2026-12-21T12:00:00.000Z,Alice,s1,trade,T4_CLOTH,1,10,0,note"
        ]);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            var result = await service.ImportCsvResultAsync(path);
            Assert.Equal(1, result.Imported);
            Assert.Equal(0, result.Skipped);
            var row = Assert.Single(await service.QueryAsync(new JournalFilter()));
            Assert.Equal("#journal_sessions:evil", row.GroupId);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    // Finding 12: whitespace decides emptiness only; the group id keeps its original text.
    [Fact]
    public async Task Finding12_ImportPreservesGroupIdWhitespace()
    {
        var path = WriteCsv([
            Header,
            "\"g-trim \",2026-12-21T12:00:00.000Z,Alice,s1,trade,T4_CLOTH,1,10,0,note"
        ]);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            var result = await service.ImportCsvResultAsync(path);
            Assert.Equal(1, result.Imported);
            Assert.Equal(0, result.Skipped);
            var row = Assert.Single(await service.QueryAsync(new JournalFilter()));
            Assert.Equal("g-trim ", row.GroupId);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
