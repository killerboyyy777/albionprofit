using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Migration coverage for pre-e58971b CSV exports: their columns differ from the
/// current layout, so reading them positionally would silently shift every field.
/// </summary>
public sealed class MigrationCsvImportTests
{
    // The legacy shape called out in the finding. It has no character column:
    // per-character journal rows did not exist when these files were exported.
    private const string LegacyHeader =
        "id,timestamp_utc,session,module,item,basis,quantity,revenue,cost,profit,note";

    // The final legacy shape, which did carry the character name.
    private const string LegacyHeaderWithCharacter =
        "id,timestamp_utc,character,session,module,item,basis,quantity,revenue,cost,profit,note";

    private const string CurrentHeaderPrefix = "group_id,timestamp_utc,character,session";

    private static string WriteCsv(params string[] lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-migration-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    [Fact]
    public async Task LegacyHeaderMapsColumnsByNameInsteadOfShiftingFields()
    {
        var path = WriteCsv(
            LegacyHeader,
            "42,2024-05-01T10:30:00Z,s1,trade,T4_BAG,Realized,3,1500,900,600,sold three bags",
            "43,2024-05-02T11:00:00Z,s1,craft,T5_BOW,Projected,2,400,250,150,\"bought, sold\"");
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);

            Assert.Equal(2, await service.ImportCsvAsync(path));
            var rows = await service.QueryAsync(new JournalFilter());
            Assert.Equal(2, rows.Count);

            var trade = Assert.Single(rows, row => row.GroupId == "42");
            Assert.Equal("", trade.CharacterId); // the 11-column legacy shape has no character
            Assert.Equal("s1", trade.SessionId);
            Assert.Equal("trade", trade.Kind);
            Assert.Equal("T4_BAG", trade.ItemId);
            Assert.Equal(3d, trade.Quantity);
            Assert.Equal(1500d, trade.RealizedSilver); // legacy revenue
            Assert.Equal(900d, trade.ProjectedSilver);  // legacy cost
            Assert.Equal("sold three bags", trade.Notes);
            Assert.Equal(new DateTimeOffset(2024, 5, 1, 10, 30, 0, TimeSpan.Zero), trade.Timestamp);

            var craft = Assert.Single(rows, row => row.GroupId == "43");
            Assert.Equal("s1", craft.SessionId);
            Assert.Equal("craft", craft.Kind);
            Assert.Equal("T5_BOW", craft.ItemId);
            Assert.Equal(2d, craft.Quantity);
            Assert.Equal(400d, craft.RealizedSilver);
            Assert.Equal(250d, craft.ProjectedSilver);
            Assert.Equal("bought, sold", craft.Notes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LegacyHeaderWithCharacterKeepsTheCharacterAndEveryOtherField()
    {
        var path = WriteCsv(
            LegacyHeaderWithCharacter,
            "44,2024-06-01T09:00:00Z,Alice,s2,trade,T4_CLOTH,Realized,5,2000,1200,800,alice trade");
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);

            Assert.Equal(1, await service.ImportCsvAsync(path));
            var row = Assert.Single(await service.QueryAsync(new JournalFilter()));

            Assert.Equal("44", row.GroupId);
            Assert.Equal("Alice", row.CharacterId);
            Assert.Equal("s2", row.SessionId);
            Assert.Equal("trade", row.Kind);
            Assert.Equal("T4_CLOTH", row.ItemId);
            Assert.Equal(5d, row.Quantity);
            Assert.Equal(2000d, row.RealizedSilver);
            Assert.Equal(1200d, row.ProjectedSilver);
            Assert.Equal("alice trade", row.Notes);
            Assert.Equal(new DateTimeOffset(2024, 6, 1, 9, 0, 0, TimeSpan.Zero), row.Timestamp);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task UnknownHeaderIsRejectedWithExpectedAndReceivedHeaders()
    {
        const string unknown = "id,timestamp_utc,who,when,what,howmuch";
        var path = WriteCsv(
            unknown,
            "1,2024-05-01T10:30:00Z,Alice,s1,trade,T4_BAG,Realized,3,1500,900,600,should not import");
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);

            var error = await Assert.ThrowsAsync<ArgumentException>(() => service.ImportCsvAsync(path));
            Assert.Contains("Unrecognized journal CSV header", error.Message, StringComparison.Ordinal);
            Assert.Contains(unknown, error.Message, StringComparison.Ordinal);
            Assert.Contains(CurrentHeaderPrefix, error.Message, StringComparison.Ordinal);
            Assert.Contains(LegacyHeader, error.Message, StringComparison.Ordinal);
            Assert.Empty(await service.QueryAsync(new JournalFilter()));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
