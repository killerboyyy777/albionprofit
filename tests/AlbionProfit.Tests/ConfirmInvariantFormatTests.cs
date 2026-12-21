using System.Globalization;

using AlbionProfit.App.Calc;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 6 (minor). Four view models formatted N0 numbers with the ambient culture,
/// so de-DE rendered "1.234" where the en-US-pinned UI expects "1,234", unlike the
/// Optimizer and StorageHistory helpers. Every N0 format now carries InvariantCulture.
/// One test guards the source shape; the other checks real output under de-DE.
/// </summary>
public sealed class ConfirmInvariantFormatTests
{
    private static readonly string[] Files =
    [
        "DashboardViewModel.cs",
        "CookingViewModel.cs",
        "CraftViewModel.cs",
        "GatheringViewModel.cs"
    ];

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("Repo root not found.");
        }
    }

    private static string Source(string file) => File.ReadAllText(
        Path.Combine(RepoRoot, "src", "AlbionProfit.App", "ViewModels", file));

    private static void InDeCulture(Action action)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            action();
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void EveryN0FormatInTheFourViewModelsIsAnchoredToInvariantCulture()
    {
        foreach (var file in Files)
        {
            var lines = Source(file).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (!line.Contains("N0", StringComparison.Ordinal)) continue;

                // ToString("N0", CultureInfo.InvariantCulture) is anchored on the line;
                // a composite "{0:N0}" is anchored by the string.Format(CultureInfo.InvariantCulture, ...)
                // call that opens on the preceding line.
                var sameLineInvariant = line.Contains("CultureInfo.InvariantCulture", StringComparison.Ordinal);
                var compositeInvariant = line.Contains(":N0", StringComparison.Ordinal)
                    && i > 0
                    && lines[i - 1].Contains("string.Format(CultureInfo.InvariantCulture", StringComparison.Ordinal);
                Assert.True(sameLineInvariant || compositeInvariant,
                    $"{file}:{i + 1} uses N0 with ambient culture: {line.Trim()}");
            }
        }
    }

    [Fact]
    public void AffectedHelpersRenderInvariantGroupingUnderDeCulture()
    {
        InDeCulture(() =>
        {
            // Dashboard snapshot age: 1,234 min, never 1.234 min.
            var age = DashboardViewModel.FormatSnapshotAge(1234d);
            Assert.Equal("Snapshot age: 1,234 min", age);
            Assert.DoesNotContain("1.234", age);

            // Gathering status: the Silver figure uses the same invariant grouping.
            var status = GatheringViewModel.FormatStatus(7, 42, 1234d, "All time");
            Assert.Equal("Gathers: 7 | Units: 42 | Silver: 1,234 | Period: All time", status);
            Assert.DoesNotContain("1.234", status);

            // Cooking and Craft were already invariant; keep all four owned files
            // covered by a real formatting assertion so none can regress.
            var actual = new ActualBasis(9012d, 3456d, 1, 1);
            foreach (var text in new[]
                     {
                         CraftViewModel.BasisText(actual, 1234d, 5678L),
                         CookingViewModel.BasisText(actual, 1234d, 5678L)
                     })
            {
                Assert.Contains("Estimated cost 1,234 / sell 5,678", text);
                Assert.DoesNotContain("1.234", text);
            }
        });
    }
}
