using AlbionProfit.App.Calc;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class WaveSourcedCoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void InstantIsTheDefaultGestureOnBothSides()
    {
        Assert.Equal(MarketChannel.Instant, MarketChannelPair.Default.Buy);
        Assert.Equal(MarketChannel.Instant, MarketChannelPair.Default.Sell);
        Assert.Equal(new AccountSettings().Channels, MarketChannelPair.Default);
    }

    [Fact]
    public void ChannelSelectsTheCorrectOrderBookSideAndFee()
    {
        const long ask = 100, bid = 80;
        Assert.Equal(ask, ChannelPricing.PriceFor(MarketChannel.Instant, true, ask, bid));
        Assert.Equal(bid, ChannelPricing.PriceFor(MarketChannel.Order, true, ask, bid));
        Assert.Equal(bid, ChannelPricing.PriceFor(MarketChannel.Instant, false, ask, bid));
        Assert.Equal(ask, ChannelPricing.PriceFor(MarketChannel.Order, false, ask, bid));
        Assert.Equal(0, ChannelPricing.SetupFeeRate(MarketChannel.Instant));
        Assert.Equal(FlipCalculator.SetupFeeRate, ChannelPricing.SetupFeeRate(MarketChannel.Order));
    }

    [Fact]
    public void IslandCitiesDefaultBothLegsToTheIslandCity()
    {
        var profile = new CharacterProfile { Name = "Alice", City = "Bridgewatch" };
        var pair = TradePreferences.IslandCities(profile, "Island", "Martlock");
        Assert.Equal("Martlock", pair.Buy);
        Assert.Equal("Martlock", pair.Sell);
        profile.CalculatorCities["Island"] = new CityPair("Martlock", "Thetford");
        Assert.Equal("Thetford", TradePreferences.IslandCities(profile, "Island", "Martlock").Sell);
    }

    [Fact]
    public void PerCalculatorChannelOverridesTheGlobalDefault()
    {
        var account = new AccountSettings { Channels = new MarketChannelPair(MarketChannel.Order, MarketChannel.Instant) };
        var profile = new CharacterProfile { Name = "Alice" };
        Assert.Equal(MarketChannel.Order, TradePreferences.Channels(profile, account, "Flipper").Buy);
        profile.CalculatorChannels["Flipper"] = MarketChannelPair.Default;
        Assert.Equal(MarketChannel.Instant, TradePreferences.Channels(profile, account, "Flipper").Buy);
    }

    [Fact]
    public void FresherLivePriceWinsButStaleLiveFallsBack()
    {
        var live = new FreshPrice(90, Now.AddMinutes(-1), "live");
        var snapshot = new FreshPrice(100, Now.AddMinutes(-30), "snapshot");
        Assert.Equal(90, PriceFreshness.Pick(Now, TimeSpan.FromHours(2), live, snapshot).Value);
        var stale = new FreshPrice(90, Now.AddHours(-5), "live");
        Assert.Equal(100, PriceFreshness.Pick(Now, TimeSpan.FromHours(2), stale, snapshot).Value);
    }

    [Fact]
    public void ActualBasisUsesWeightedRealPrices()
    {
        var trades = new[]
        {
            new ActualTrade(1, Now, "Alice", "T4_CLOTH", "buy", 2, 100, "Martlock", MarketChannel.Instant, "manual"),
            new ActualTrade(2, Now, "Alice", "T4_CLOTH", "buy", 8, 200, "Martlock", MarketChannel.Order, "captured"),
            new ActualTrade(3, Now, "Alice", "T4_CLOTH", "sell", 5, 300, "Caerleon", MarketChannel.Instant, "captured")
        };
        var basis = ActualCostBasis.From(trades);
        Assert.Equal(180, basis.BuyPrice);
        Assert.Equal(300, basis.SellPrice);
        Assert.Equal(2, basis.BuyLegs);
    }

    [Fact]
    public async Task ChannelAndCityChoicesPersistPerCharacter()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-prefs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new ProfileStore(Path.Combine(root, "profile.db"));
            var account = new AccountSettings { Server = "europe", Channels = new MarketChannelPair(MarketChannel.Order, MarketChannel.Instant) };
            var character = new CharacterProfile
            {
                Name = "Alice",
                CalculatorChannels = { ["Flipper"] = MarketChannelPair.Default },
                CalculatorCities = { ["Island"] = new CityPair("Martlock", "Thetford") }
            };
            await store.SaveAccountAsync(account);
            await store.SaveCharacterAsync(character);

            var loaded = await store.LoadStateAsync();
            Assert.Equal(MarketChannel.Order, loaded.Account.Channels.Buy);
            Assert.Equal(MarketChannel.Instant, loaded.Active!.CalculatorChannels["Flipper"].Sell);
            Assert.Equal("Martlock", loaded.Active.CalculatorCities["Island"].Buy);
        }
        finally { Directory.Delete(root, true); }
    }
}
