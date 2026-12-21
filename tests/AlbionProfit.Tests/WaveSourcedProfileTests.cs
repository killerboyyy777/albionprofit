using System.Collections.ObjectModel;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Profile-tab trade-source settings: global/per-calculator channel and city choices
/// and manual actual-trade entry. All stores use temporary files, never AODP or the
/// installed app's SQLite files.
/// </summary>
public sealed class WaveSourcedProfileTests
{
    private static string NewDb() =>
        Path.Combine(Path.GetTempPath(), $"albionprofit-wave-sourced-{Guid.NewGuid():N}.db");

    [Fact]
    public void ChannelsDefaultToInstantAndCitiesFollowTheCharacter()
    {
        var account = new AccountSettings();
        var character = new CharacterProfile { Name = "Alice", City = "Martlock" };

        Assert.Equal(MarketChannel.Instant, MarketChannelPair.Default.Buy);
        Assert.Equal(MarketChannel.Instant, MarketChannelPair.Default.Sell);
        Assert.Equal(MarketChannel.Instant, account.Channels.Buy);
        Assert.Equal(MarketChannel.Instant, account.Channels.Sell);

        var channels = TradePreferences.Channels(character, account, "Flipper");
        Assert.Equal(MarketChannel.Instant, channels.Buy);
        Assert.Equal(MarketChannel.Instant, channels.Sell);
        Assert.Equal(new CityPair("Martlock", "Martlock"), TradePreferences.Cities(character, "Flipper"));
        Assert.Equal(new CityPair("Bridgewatch", "Bridgewatch"),
            TradePreferences.IslandCities(character, "Island", "Bridgewatch"));
    }

    [Fact]
    public async Task EveryCalculatorRowStartsAtInstantAndTheCharacterCity()
    {
        var path = NewDb();
        try
        {
            await using var store = new ProfileStore(path);
            var character = new CharacterProfile { Name = "Alice", City = "Martlock" };
            var state = new ProfileState(new AccountSettings(),
                new ObservableCollection<CharacterProfile> { character }, character);
            var vm = new ProfileViewModel(store, state);

            Assert.Equal(MarketChannel.Instant, vm.GlobalBuyChannel);
            Assert.Equal(MarketChannel.Instant, vm.GlobalSellChannel);
            Assert.Equal(ProfileViewModel.TradeCalculators.Length, vm.CalculatorTrades.Count);
            foreach (var row in vm.CalculatorTrades)
            {
                Assert.Equal(MarketChannel.Instant, row.BuyChannel);
                Assert.Equal(MarketChannel.Instant, row.SellChannel);
                Assert.Equal("Martlock", row.BuyCity);
                Assert.Equal("Martlock", row.SellCity);
            }
            Assert.Contains("Black Market", vm.CalculatorTrades.Select(row => row.Calculator));
            Assert.Contains("Transport", vm.CalculatorTrades.Select(row => row.Calculator));
            Assert.DoesNotContain("Alerts", vm.CalculatorTrades.Select(row => row.Calculator));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task GlobalAndPerCalculatorChoicesMapToPersistedOverrides()
    {
        var path = NewDb();
        try
        {
            await using (var store = new ProfileStore(path))
            {
                var character = new CharacterProfile { Name = "Alice", City = "Martlock" };
                var state = new ProfileState(new AccountSettings(),
                    new ObservableCollection<CharacterProfile> { character }, character);
                var vm = new ProfileViewModel(store, state);

                vm.GlobalBuyChannel = MarketChannel.Order;
                var flipper = vm.CalculatorTrades.Single(row => row.Calculator == "Flipper");
                flipper.SellChannel = MarketChannel.Order;
                flipper.BuyCity = "Caerleon";
                var island = vm.CalculatorTrades.Single(row => row.Calculator == "Island");
                island.SellCity = "Fort Sterling";

                vm.ApplyTradePreferenceOverrides(character);

                Assert.Equal(MarketChannel.Order, state.Account.Channels.Buy);
                Assert.Equal(MarketChannel.Instant, state.Account.Channels.Sell);
                // The row followed the global buy change, then got an explicit sell override.
                Assert.Equal(new MarketChannelPair(MarketChannel.Order, MarketChannel.Order),
                    character.CalculatorChannels["Flipper"]);
                Assert.Equal(new CityPair("Caerleon", "Martlock"), character.CalculatorCities["Flipper"]);
                Assert.Equal(new CityPair("Martlock", "Fort Sterling"), character.CalculatorCities["Island"]);
                // Untouched rows must not freeze a default that later global changes should move.
                Assert.False(character.CalculatorChannels.ContainsKey("Sniper"));
                Assert.False(character.CalculatorCities.ContainsKey("Sniper"));

                await store.SaveAccountAsync(state.Account);
                await store.SaveCharacterAsync(character);
            }

            await using var reopened = new ProfileStore(path);
            var loaded = await reopened.LoadStateAsync();
            Assert.Equal(MarketChannel.Order, loaded.Account.Channels.Buy);
            Assert.Equal(MarketChannel.Instant, loaded.Account.Channels.Sell);
            var alice = Assert.Single(loaded.Characters);
            Assert.Equal(new MarketChannelPair(MarketChannel.Order, MarketChannel.Order),
                alice.CalculatorChannels["Flipper"]);
            Assert.Equal(new CityPair("Caerleon", "Martlock"), alice.CalculatorCities["Flipper"]);
            Assert.Equal(new CityPair("Martlock", "Fort Sterling"), alice.CalculatorCities["Island"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task GlobalChannelChangeMovesOnlyRowsThatWereFollowingIt()
    {
        var path = NewDb();
        try
        {
            await using var store = new ProfileStore(path);
            var character = new CharacterProfile { Name = "Alice", City = "Martlock" };
            character.CalculatorChannels["Sniper"] = new MarketChannelPair(MarketChannel.Instant, MarketChannel.Order);
            var state = new ProfileState(new AccountSettings(),
                new ObservableCollection<CharacterProfile> { character }, character);
            var vm = new ProfileViewModel(store, state);

            vm.GlobalBuyChannel = MarketChannel.Order;

            var flipper = vm.CalculatorTrades.Single(row => row.Calculator == "Flipper");
            var sniper = vm.CalculatorTrades.Single(row => row.Calculator == "Sniper");
            Assert.Equal(MarketChannel.Order, flipper.BuyChannel);
            Assert.Equal(MarketChannel.Instant, sniper.BuyChannel); // explicit override kept
            Assert.Equal(MarketChannel.Order, sniper.SellChannel);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ManualTradeIsRecordedWithManualSourceAndListed()
    {
        var tradePath = NewDb();
        var profilePath = NewDb();
        try
        {
            await using var trades = new ActualTradeStore(tradePath);
            await using var profiles = new ProfileStore(profilePath);
            var character = new CharacterProfile { Name = "Alice", City = "Martlock" };
            var state = new ProfileState(new AccountSettings(),
                new ObservableCollection<CharacterProfile> { character }, character);
            var vm = new ProfileViewModel(profiles, state, actualTrades: () => trades);

            vm.NewTradeItemId = "T4_CLOTH";
            vm.NewTradeSide = "buy";
            vm.NewTradeQuantity = 3;
            vm.NewTradeUnitPrice = 1200;
            vm.NewTradeCity = ""; // falls back to the character's city
            vm.NewTradeChannel = MarketChannel.Order;

            await vm.AddActualTradeAsync();

            var recorded = Assert.Single(await trades.ListAsync("Alice", "T4_CLOTH"));
            Assert.Equal("buy", recorded.Side);
            Assert.Equal(3, recorded.Quantity);
            Assert.Equal(1200, recorded.UnitPrice);
            Assert.Equal("Martlock", recorded.City);
            Assert.Equal(MarketChannel.Order, recorded.Channel);
            Assert.Equal("manual", recorded.Source);
            Assert.Contains("Recorded", vm.StatusMessage);

            var row = Assert.Single(vm.RecentActualTrades);
            Assert.Equal(recorded.Id, row.Id);
            Assert.Equal("manual", row.Source);

            // Invalid input must be rejected without writing a row.
            vm.NewTradeQuantity = 0;
            await vm.AddActualTradeAsync();
            Assert.Single(await trades.ListAsync("Alice", "T4_CLOTH"));
            Assert.Contains("Quantity", vm.StatusMessage);
        }
        finally
        {
            File.Delete(tradePath);
            File.Delete(profilePath);
        }
    }
}
