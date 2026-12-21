using AlbionProfit.App.Capture;
using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class Wave9CoreTests
{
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

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    [Fact]
    public void MarkCommandsRequireFullyPricedResult()
    {
        var vm = Source("ViewModels", "CraftViewModel.cs");
        Assert.Equal(2, Count(vm, "_ => Result is { MissingMaterial: null })"));
    }

    [Fact]
    public void OverallBodyDeadlineIsConfigurable()
    {
        var options = Source("Data", "AodpOptions.cs");
        Assert.Contains("public TimeSpan TotalBodyReadTimeout", options);
        var client = Source("Data", "AodpClient.cs");
        Assert.Contains("_options.TotalBodyReadTimeout", client);
        Assert.Contains("overall.CancelAfter(_totalBodyReadTimeout)", client);
    }

    [Fact]
    public void AllPriceDerivedFiguresUseTheMissingPriceStyle()
    {
        foreach (var view in new[] { "CraftingView.xaml", "CookingView.xaml" })
        {
            var xaml = Source("Views", view);
            Assert.Contains("CostWhenPricedStyle", xaml);
            foreach (var figure in new[]
                     { "MarginBm", "MarginCity", "TotalSilverCost", "CostPerUnit" })
            {
                var index = xaml.IndexOf(figure, StringComparison.Ordinal);
                if (index < 0) continue; // not every view shows every figure
                Assert.Contains("CostWhenPricedStyle", xaml[Math.Max(0, index - 200)..index]);
            }
        }
    }

    [Fact]
    public void MailInfosSkipsMalformedTimestamps()
    {
        var infos = TradeEventParser.ParseMailInfos(new Dictionary<byte, object>
        {
            [3] = new long[] { 1, 2 },
            [7] = new[] { "a", "b" },
            [11] = new[] { "purchase", "sale" },
            [12] = new long[] { 0, long.MaxValue }
        });
        Assert.Single(infos);
        Assert.Equal(1, infos[0].MailId);
    }

    private static int Count(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
