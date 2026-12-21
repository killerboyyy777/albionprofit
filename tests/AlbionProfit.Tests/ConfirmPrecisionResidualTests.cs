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
}
