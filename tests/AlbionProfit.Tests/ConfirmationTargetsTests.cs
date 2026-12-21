using AlbionProfit.App.Calc;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Confirmation residuals: display labels, alert fingerprints and CSV leg identity.</summary>
public sealed class ConfirmationTargetsTests
{
    private static readonly DateTimeOffset When = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found.");
            return dir.FullName;
        }
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(RepoRoot, relative));

    private static Opportunity Flip(string origin) => new(
        "Flipper", "city-flip", "T4_CLOTH", "Black Market", 100, 10, 50, 1, 2, When, 0.8,
        Origin: origin, TargetLabel: $"{origin} → Black Market");

    [Fact]
    public void DashboardAndOptimizerShowTheRouteLabelNotJustTheSellCity()
    {
        var property = typeof(Opportunity).GetProperty("TargetDisplay");
        Assert.NotNull(property);

        var flip = Flip("Bridgewatch");
        Assert.Equal("Black Market", flip.Target); // watch rules still match the real sell city
        Assert.Equal("Bridgewatch → Black Market", flip.TargetDisplay);
        Assert.Equal("Lymhurst", new Opportunity("x", "y", "i", "Lymhurst", 1, 1, 1, 1, 1, When, 1)
            .TargetDisplay); // falls back when no label exists

        foreach (var view in new[] { "DashboardView", "OptimizerView" })
        {
            var xaml = Read($"src/AlbionProfit.App/Views/{view}.xaml");
            Assert.Contains("Header=\"Target\" Binding=\"{Binding Opportunity.TargetDisplay}\"", xaml);
            Assert.DoesNotContain("Header=\"Target\" Binding=\"{Binding Opportunity.Target}\"", xaml);
        }
    }

    [Fact]
    public void AlertFingerprintKeepsDifferentBuyCitiesApart()
    {
        var center = new AlertCenter();
        var first = center.Raise(Flip("Bridgewatch"), When, "Alice");
        var second = center.Raise(Flip("Lymhurst"), When, "Alice");
        var duplicate = center.Raise(Flip("Bridgewatch"), When, "Alice");

        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
        Assert.Equal(first.Fingerprint, duplicate.Fingerprint);
        Assert.Equal(2, center.Visible(When).Count);
        Assert.Equal("Bridgewatch → Black Market", first.Route); // display label retained
    }

    [Fact]
    public async Task StoredGroupWithWrongBodiesIsRepairedEvenWhenRowCountMatches()
    {
        const string header =
            "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";
        var rows = Enumerable.Range(0, 3).Select(minute =>
            $"g1,2026-12-20T12:{minute:00}:00.000Z,Alice,s1,trade,T4_CLOTH,1,10,0,note-g1-{minute:00}");
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-confirm-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", new[] { header }.Concat(rows)) + "\n");
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            // Three rows with the SAME group id but foreign bodies: a count check would
            // treat the group as complete and skip the import forever.
            for (var minute = 0; minute < 3; minute++)
                await service.AddAsync(new JournalEntryInput("trade", When.AddMinutes(minute),
                    "Alice", "s1", "T4_CLOTH", 1, 10, 0, "foreign-body", "g1"));

            Assert.Equal(3, await service.ImportCsvAsync(path));
            var imported = await service.QueryAsync(new JournalFilter());
            Assert.Equal(3, imported.Count);
            Assert.All(imported, row =>
                Assert.StartsWith("note-g1-", row.Notes, StringComparison.Ordinal));

            Assert.Equal(0, await service.ImportCsvAsync(path)); // now genuinely complete
        }
        finally
        {
            File.Delete(path);
        }
    }
}
