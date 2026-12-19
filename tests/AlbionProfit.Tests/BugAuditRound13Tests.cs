using AlbionProfit.App.Capture.Protocol18;
using AlbionProfit.App.Journal;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound13Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task MultiLegGroupRoundTripsThroughCsv()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-multileg-{Guid.NewGuid():N}.csv");
        var group = Guid.NewGuid().ToString("N");
        try
        {
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                await service.AddAsync(new JournalEntryInput("trade", Now, "Alice", "s1", "T4_CLOTH",
                    1, 100, 0, "leg one", group));
                await service.AddAsync(new JournalEntryInput("trade", Now, "Alice", "s1", "T4_WOOD",
                    2, 50, 0, "leg two", group));
                await service.ExportCsvAsync(path, new JournalFilter());
            }
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                Assert.Equal(2, await service.ImportCsvAsync(path));
                var rows = await service.QueryAsync(new JournalFilter());
                Assert.Equal(2, rows.Count);
                Assert.All(rows, row => Assert.Equal(group, row.GroupId));
                Assert.Equal(0, await service.ImportCsvAsync(path)); // re-import stays deduped
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void BufferGrowthClampsAtIntMaxWithoutOverflow()
    {
        Assert.Equal(int.MaxValue, Protocol18Stream.GrowCapacity(1 << 29, int.MaxValue));
        Assert.Equal(3, Protocol18Stream.GrowCapacity(0, 3));
        Assert.Equal(8, Protocol18Stream.GrowCapacity(4, 5));
    }
}
