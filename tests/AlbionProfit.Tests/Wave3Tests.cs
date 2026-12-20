using AlbionProfit.App.Calc;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class Wave3Tests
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
    public void CountdownCancellationNeverSkipsCancel()
    {
        var source = Source("Services", "AppServices.cs");
        var start = source.IndexOf("private static void CancelCloseCountdown()", StringComparison.Ordinal);
        Assert.True(start > 0);
        var body = source[start..(start + 500)];
        Assert.Contains("countdown.Cancel();", body);
        Assert.DoesNotContain("countdown.IsLoaded", body);
    }

    [Fact]
    public void ProfileSwitchRefusesToPersistWhenSessionDidNotMove()
    {
        var source = Source("Profile", "ProfileViewModel.cs");
        var start = source.IndexOf("public async Task SwitchAsync(string name)", StringComparison.Ordinal);
        var body = source[start..(start + 900)];
        Assert.Contains("Sessions.CurrentCharacter", body);
        Assert.Contains("return;", body);
        Assert.True(body.IndexOf("Sessions.CurrentCharacter", StringComparison.Ordinal)
                    < body.IndexOf("_store.SetActiveAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void AbsurdAskWithoutANormalIsMissing()
    {
        var cleaner = new PriceCleaner();
        var price = cleaner.CleanAsk(long.MaxValue, 0, null, DateTimeOffset.UtcNow,
            PriceKind.CityAsk);
        Assert.Equal(0, price.Value);
        Assert.True(price.Capped);
        Assert.True(price.Suspicious);
        Assert.Equal("missing", price.Source);
    }

    [Fact]
    public void EveryEnchantingMoneyFieldHidesOnMissingPrices()
    {
        var xaml = Source("Views", "EnchantingView.xaml");
        foreach (var binding in new[]
                 { "Result.TotalCost", "Result.FinalPrice", "Result.TotalProfit" })
        {
            var index = xaml.IndexOf(binding, StringComparison.Ordinal);
            Assert.True(index > 0, $"missing {binding}");
            var tail = xaml[index..(index + 500)];
            Assert.Contains("HasMissingPrices", tail);
            Assert.Contains("Collapsed", tail);
        }
        Assert.Contains("Binding BasePrice", xaml);
        Assert.Contains("Binding EnchantedPrice", xaml);
        Assert.Equal(3, CountOccurrences(xaml, "DataContext.HasMissingPrices, ElementName=Root"));
    }

    private static int CountOccurrences(string text, string needle)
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
