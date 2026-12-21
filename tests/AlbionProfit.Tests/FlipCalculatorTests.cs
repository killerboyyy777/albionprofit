using AlbionProfit.App.Calc;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class FlipCalculatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static FlipInput Input() => new()
    {
        ItemId = "T4_CLOTH",
        BuyCity = "Bridgewatch",
        SellCity = "Black Market",
        BuyPrice = 1000,
        SellPrice = 2000,
        BuyPriceAt = Now,
        SellPriceAt = Now,
        Volume7d = 500,
        Median7d = 1500,
        Tier = 4,
        Enchantment = 0,
        Premium = false,
        TaxRate = 0.08,
        Gesture = ExitGesture.FillBuyOrder,
        TimePerAction = TimeSpan.FromHours(1),
        TierCap = 8,
        EnchantCap = 3,
        Filters = new FlipFilterOptions
        {
            MaxPriceAge = TimeSpan.FromHours(2),
            MinVolume7d = 10,
            TrollMultiple = 3
        }
    };

    [Fact]
    public void FillGesturePaysSalesTaxOnly()
    {
        var result = FlipCalculator.Calculate(Input(), Now);

        Assert.True(result.IsAllowed);
        Assert.Equal(160, result.Tax);
        Assert.Equal(0, result.SetupFee);
        Assert.Equal(840, result.NetProfit);
        Assert.Equal(84, result.RoiPercent);
        Assert.Equal(840, result.SilverPerHour);
    }

    [Fact]
    public void PremiumCapsTaxAtFourPercent()
    {
        var input = Input() with { Premium = true };
        var result = FlipCalculator.Calculate(input, Now);

        Assert.Equal(80, result.Tax);
        Assert.Equal(920, result.NetProfit);
        Assert.Equal(92, result.RoiPercent);
    }

    [Fact]
    public void PostingASellOrderAddsTheTwoAndAHalfPercentSetupFee()
    {
        var input = Input() with { Gesture = ExitGesture.PostSellOrder };
        var result = FlipCalculator.Calculate(input, Now);

        Assert.Equal(160, result.Tax);
        // Setup fee is multiplicative on after-tax proceeds and rounded up once.
        Assert.Equal(46, result.SetupFee);
        Assert.Equal(794, result.NetProfit);
        Assert.Equal(79.4, result.RoiPercent, 1);
        Assert.Equal(1794, result.NetRevenue);
    }

    [Fact]
    public void TimePerActionDrivesSilverPerHour()
    {
        var input = Input() with { TimePerAction = TimeSpan.FromMinutes(30) };
        var result = FlipCalculator.Calculate(input, Now);

        Assert.Equal(1680, result.SilverPerHour);
    }

    [Fact]
    public void TrollFilterRejectsPricesAboveTheMedianMultiple()
    {
        var input = Input() with { Median7d = 100 };
        var result = FlipCalculator.Calculate(input, Now);

        Assert.False(result.IsAllowed);
        Assert.Equal("Troll price", result.RejectReason);
    }

    [Fact]
    public void VolumeAgeAndCapsAreEnforced()
    {
        Assert.Equal("Low volume", FlipCalculator.Calculate(Input() with { Volume7d = 5 }, Now).RejectReason);
        Assert.Equal("Unknown price age", FlipCalculator.Calculate(Input() with { BuyPriceAt = null }, Now).RejectReason);
        Assert.Equal("Stale price",
            FlipCalculator.Calculate(Input() with { SellPriceAt = Now - TimeSpan.FromHours(3) }, Now).RejectReason);
        Assert.Equal("Above tier cap", FlipCalculator.Calculate(Input() with { Tier = 9 }, Now).RejectReason);
        Assert.Equal("Above enchant cap", FlipCalculator.Calculate(Input() with { Enchantment = 4 }, Now).RejectReason);
        Assert.Equal("No net profit", FlipCalculator.Calculate(Input() with { SellPrice = 1000 }, Now).RejectReason);
    }

    [Fact]
    public void AllFiltersCanBeDisabled()
    {
        var input = Input() with
        {
            Median7d = 10,
            Volume7d = 1,
            BuyPriceAt = null,
            SellPriceAt = null,
            Filters = new FlipFilterOptions
            {
                MaxPriceAge = TimeSpan.Zero,
                MinVolume7d = 0,
                TrollMultiple = 1
            }
        };
        Assert.True(FlipCalculator.Calculate(input, Now).IsAllowed);
    }
}
