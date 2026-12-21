using System.Reflection;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Final precision residuals: exact budget comparison and one-pass path redaction.</summary>
public sealed class ConfirmPrecisionResidualTests
{
    [Fact]
    public void HugeBudgetKeepsTheAffordableUnit()
    {
        var route = new TransportRoute(
            "Bridgewatch", "Black Market", "T4_CLOTH",
            BuyPrice: 16_999_999_999_999_947,
            SellPrice: 30_999_999_999_999_947,
            WeightPerUnit: 1, CarryWeight: 1, Budget: 16_999_999_999_999_948,
            Premium: false, PostSellOrder: false, TimeSpan.FromHours(1), 1);

        var result = TransportCalculator.Calculate(route);
        Assert.Equal(1, result.Quantity);
        Assert.True(result.BudgetOk);
    }

    [Fact]
    public void ExponentNotationBudgetIsAcceptedWithoutFormatException()
    {
        var route = new TransportRoute(
            "Bridgewatch", "Black Market", "T4_CLOTH",
            BuyPrice: 1000, SellPrice: 2000, WeightPerUnit: 1, CarryWeight: 1,
            Budget: 5.155425347733411e17, Premium: false, PostSellOrder: false,
            TimeSpan.FromHours(1), 1);

        var result = TransportCalculator.Calculate(route); // decimal parsing used to throw
        Assert.Equal(1, result.Quantity);
        Assert.True(result.BudgetOk);
    }

    [Fact]
    public void ExactDoubleOvershootIsClampedWithoutRoundingViaStrings()
    {
        var route = new TransportRoute(
            "Bridgewatch", "Black Market", "T4_CLOTH",
            BuyPrice: 2_090_697_484_994_367,
            SellPrice: 3_000_000_000_000_000,
            WeightPerUnit: 1, CarryWeight: 100, Budget: 98_262_781_794_735_250,
            Premium: false, PostSellOrder: false, TimeSpan.FromHours(1), 1);

        var result = TransportCalculator.Calculate(route);
        // 47 units cost 98,262,781,794,735,249 but the double Budget's exact value is
        // 98,262,781,794,735,248, so the exact integer compare must step down to 46.
        Assert.Equal(46, result.Quantity);
        Assert.True(result.BudgetOk);
    }

    [Fact]
    public void SecondDrivePathIsRedactedInOnePass()
    {
        var sanitize = typeof(CaptureLog).GetMethod("SanitizePaths",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var input = @"Could not open C:\a\b failed: C:\c\d also failed";
        var output = (string)sanitize.Invoke(null, [input])!;

        Assert.Equal(@"Could not open b failed: d also failed", output);
        Assert.DoesNotContain("C:\\", output, StringComparison.Ordinal);
        Assert.Equal(output, (string)sanitize.Invoke(null, [output])!); // idempotent
    }

    [Fact]
    public void UrlsAreLeftUntouched()
    {
        var sanitize = typeof(CaptureLog).GetMethod("SanitizePaths",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal("see http://example.com/x",
            (string)sanitize.Invoke(null, ["see http://example.com/x"])!);
        Assert.Equal("ftp://host/a/b failed",
            (string)sanitize.Invoke(null, ["ftp://host/a/b failed"])!);
    }

    [Fact]
    public void DriveThenUncAreBothRedacted()
    {
        var sanitize = typeof(CaptureLog).GetMethod("SanitizePaths",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var output = (string)sanitize.Invoke(null, [@"C:\one\ and \\server\share\two\"])!;
        Assert.DoesNotContain("server", output, StringComparison.Ordinal);
        Assert.DoesNotContain("C:\\", output, StringComparison.Ordinal);
        Assert.Contains(" and ", output, StringComparison.Ordinal);
        Assert.Contains("two", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RootOnlyPathsAreFullyRedacted()
    {
        var sanitize = typeof(CaptureLog).GetMethod("SanitizePaths",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        Assert.Equal(string.Empty, (string)sanitize.Invoke(null, [@"C:\"])!);

        var unc = (string)sanitize.Invoke(null, [@"\\server\share"])!;
        Assert.DoesNotContain("server", unc, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\\", unc, StringComparison.Ordinal);
        var uncTrailing = (string)sanitize.Invoke(null, [@"\\server\share\"])!;
        Assert.DoesNotContain("server", uncTrailing, StringComparison.Ordinal);
        Assert.Equal("b", (string)sanitize.Invoke(null, [@"C:\a\b\"])!);
        Assert.Equal("a", (string)sanitize.Invoke(null, [@"C:\a\"])!);
        Assert.Equal("Users", (string)sanitize.Invoke(null, [@"C:\Users\"])!);
        Assert.Equal("Program Files", (string)sanitize.Invoke(null, [@"C:\Program Files\"])!);

        var twoPaths = (string)sanitize.Invoke(null, [@"drive C:\ and C:\x\"])!;
        Assert.Contains(" and ", twoPaths, StringComparison.Ordinal);
        Assert.DoesNotContain("C:\\", twoPaths, StringComparison.Ordinal);
        Assert.Contains("x", twoPaths, StringComparison.Ordinal);
    }
}
