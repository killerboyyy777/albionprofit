using System.Globalization;
using AlbionProfit.App.Calc;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Locale sweep regressions: user-entered numbers honour the current culture (with an
/// invariant fallback) while displayed numbers stay invariant because the UI is en-US.
/// </summary>
public sealed class SweepLocaleTests
{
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

    // Finding 5: numeric inputs try CurrentCulture first, then invariant.

    [Fact]
    public void MinMarginAcceptsCommaDecimalInCurrentCulture()
    {
        InDeCulture(() =>
        {
            Assert.True(WatchlistViewModel.TryParseMinMargin("12,5", out var parsed));
            Assert.Equal(12.5d, parsed);
        });
    }

    [Fact]
    public void MinMarginStillRejectsGenuinelyInvalidInput()
    {
        InDeCulture(() =>
        {
            Assert.False(WatchlistViewModel.TryParseMinMargin("abc", out _));
            Assert.False(WatchlistViewModel.TryParseMinMargin("12,5x", out _));
        });
    }

    [Fact]
    public void MinMarginFallsBackToInvariantForDotDecimal()
    {
        InDeCulture(() =>
        {
            // de-DE treats '.' as a group separator; the invariant fallback must still read it.
            Assert.True(WatchlistViewModel.TryParseMinMargin("12.5", out var parsed));
            Assert.Equal(12.5d, parsed);
        });
    }

    [Fact]
    public void MaxBuyFollowsTheSameCultureThenInvariantRule()
    {
        InDeCulture(() =>
        {
            Assert.True(WatchlistViewModel.TryParseMaxBuy("1234", out var whole));
            Assert.Equal(1234L, whole);
            // A fractional value is not a whole number, so it stays invalid in every culture.
            Assert.False(WatchlistViewModel.TryParseMaxBuy("12,5", out _));
            Assert.False(WatchlistViewModel.TryParseMaxBuy("abc", out _));
        });
    }

    // Finding 7: BasisText formats with InvariantCulture, never the thread culture.

    [Fact]
    public void CraftBasisTextUsesInvariantGroupingUnderDeCulture()
    {
        InDeCulture(() =>
        {
            var actual = new ActualBasis(9012d, 3456d, 1, 1);
            var text = CraftViewModel.BasisText(actual, 1234d, 5678L);
            Assert.Equal(
                "Estimated cost 1,234 / sell 5,678; actual buy 9,012 / sell 3,456 "
                + "(Actual sell / estimated cost).",
                text);
            Assert.DoesNotContain("1.234", text);
            Assert.DoesNotContain("9.012", text);
        });
    }

    [Fact]
    public void CookingBasisTextUsesInvariantGroupingUnderDeCulture()
    {
        InDeCulture(() =>
        {
            var actual = new ActualBasis(9012d, 3456d, 1, 1);
            var text = CookingViewModel.BasisText(actual, 1234d, 5678L);
            Assert.Equal(
                "Estimated cost 1,234 / sell 5,678; actual buy 9,012 / sell 3,456 "
                + "(Actual sell / estimated cost).",
                text);
            Assert.DoesNotContain("1.234", text);
            Assert.DoesNotContain("9.012", text);
        });
    }

    [Fact]
    public void BasisTextKeepsTheNoActualsAndNotAvailableBranches()
    {
        InDeCulture(() =>
        {
            var none = new ActualBasis(null, null, 0, 0);
            Assert.Equal("Snapshot estimate only - no actual trades recorded.",
                CraftViewModel.BasisText(none, 1234d, 5678L));
            Assert.Equal("Snapshot estimate only - no actual trades recorded.",
                CookingViewModel.BasisText(none, 1234d, 5678L));

            var buyOnly = new ActualBasis(9012d, null, 1, 0);
            Assert.Contains("actual buy 9,012 / sell n/a", CraftViewModel.BasisText(buyOnly, 1234d, 5678L));
            Assert.Contains("actual buy 9,012 / sell n/a", CookingViewModel.BasisText(buyOnly, 1234d, 5678L));
        });
    }
}
