using AlbionProfit.App.Calc;

namespace AlbionProfit.App.Profile;

/// <summary>Resolves global and per-calculator trade choices for a character.</summary>
public static class TradePreferences
{
    public static MarketChannelPair Channels(CharacterProfile profile, AccountSettings account, string calculator) =>
        profile.CalculatorChannels.GetValueOrDefault(calculator, account.Channels);

    public static CityPair Cities(CharacterProfile profile, string calculator) =>
        profile.CalculatorCities.GetValueOrDefault(calculator, new CityPair(profile.City, profile.City));

    /// <summary>An island is reachable only from its own city, so both legs default there.</summary>
    public static CityPair IslandCities(CharacterProfile profile, string calculator, string islandCity) =>
        profile.CalculatorCities.GetValueOrDefault(calculator, CityPair.Default(islandCity));
}
