using System.Collections.ObjectModel;
using System.Globalization;
using AlbionProfit.App.Calc;

namespace AlbionProfit.App.Profile;

/// <summary>Settings shared by every character on the account.</summary>
public sealed class AccountSettings
{
    public string Server { get; set; } = "europe";

    public bool Premium { get; set; }

    public double DefaultTaxRate { get; set; } = 0.08;

    /// <summary>Global defaults; a character/calculator may override either side.</summary>
    public MarketChannelPair Channels { get; set; } = MarketChannelPair.Default;
}

/// <summary>
/// Maps the 39 dataset item categories onto the seven profile groups the user edits.
/// Items without a dataset category (refined materials, enchanting and island inputs)
/// are grouped by id so their caps can be applied too.
/// </summary>
public static class ProfileCategories
{
    private static readonly Dictionary<string, string> DatasetGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["arcanestaff"] = "weapons", ["axe"] = "weapons", ["bow"] = "weapons",
        ["crossbow"] = "weapons", ["cursestaff"] = "weapons", ["dagger"] = "weapons",
        ["firestaff"] = "weapons", ["froststaff"] = "weapons", ["hammer"] = "weapons",
        ["holystaff"] = "weapons", ["knuckles"] = "weapons", ["mace"] = "weapons",
        ["naturestaff"] = "weapons", ["quarterstaff"] = "weapons",
        ["shapeshifterstaff"] = "weapons", ["spear"] = "weapons", ["sword"] = "weapons",
        ["offhand"] = "weapons",
        ["cloth_armor"] = "armor", ["cloth_helmet"] = "armor", ["cloth_shoes"] = "armor",
        ["leather_armor"] = "armor", ["leather_helmet"] = "armor", ["leather_shoes"] = "armor",
        ["plate_armor"] = "armor", ["plate_helmet"] = "armor", ["plate_shoes"] = "armor",
        ["cape"] = "armor", ["cape_faction"] = "armor", ["bag"] = "armor",
        ["satchel"] = "armor", ["mount"] = "armor", ["royal"] = "armor",
        ["gatherer"] = "gathering", ["tool"] = "gathering", ["bait"] = "gathering",
        ["furniture"] = "island"
    };

    public static string For(string? category, string id)
    {
        if (!string.IsNullOrEmpty(category) && DatasetGroups.TryGetValue(category, out var group))
            return group;

        var upper = id.ToUpperInvariant();
        if (upper.Contains("FARM") || upper.Contains("SEED") || upper.Contains("ANIMAL")) return "island";
        if (upper.Contains("MEAL") || upper.Contains("POTION")) return "consumables";
        if (upper.Contains("FOOD") || upper.Contains("MEAL")
            || upper.Contains("DISH") || upper.Contains("HEAL") || upper.Contains("SOUP")
            || upper.Contains("STEW") || upper.Contains("BREAD") || upper.Contains("PIE")) return "consumables";
        if (upper.Contains("RUNE") || upper.Contains("SOUL") || upper.Contains("RELIC")
            || upper.Contains("PLANKS") || upper.Contains("STONEBLOCK") || upper.Contains("METALBAR")
            || upper.Contains("LEATHER") || upper.Contains("CLOTH")) return "refining";
        if (upper.Contains("ORE") || upper.Contains("WOOD") || upper.Contains("STONE")
            || upper.Contains("ROCK") || upper.Contains("HIDE") || upper.Contains("FIBER")
            || upper.Contains("FISHING")) return "gathering";
        if (upper.Contains("JOURNAL")) return "crafting";
        return "crafting";
    }
}

/// <summary>Per-character settings. Account-wide values live in <see cref="AccountSettings"/>.</summary>
public sealed class CharacterProfile
{
    public static readonly string[] Categories =
        ["weapons", "armor", "refining", "crafting", "gathering", "consumables", "island"];

    public string Name { get; set; } = "";

    /// <summary>Optional gameinfo id used to reconcile capture events with a character.</summary>
    public string PlayerId { get; set; } = "";

    /// <summary>Default no premium. Capture may update this when the game exposes it.</summary>
    public bool Premium { get; set; }

    /// <summary>Manual override; capture silver events update it when available.</summary>
    public long WalletSilver { get; set; }

    /// <summary>Materials on hand from captured storage history or manual entry.</summary>
    public Dictionary<string, long> MaterialsOnHand { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Opt-in: hide or grey out opportunities this character cannot do. Default off.</summary>
    public bool OnlyAffordable { get; set; }

    /// <summary>Per-criterion switches; all default off.</summary>
    public DoabilityFilters Filters { get; set; } = new();

    public int FocusPool { get; set; } = 30_000;

    public string City { get; set; } = "Bridgewatch";

    public double Budget { get; set; } = 1_000_000;

    public double CarryWeight { get; set; } = 400;

    public int IslandSize { get; set; } = 1;

    // These three are mirrored into the preference map as well as their own columns.
    // Whole-row saves persist a detached clone from ProfileStateAccess, whose copy
    // predates these values; keeping the string form in LearnedPreferences lets that
    // clone carry them across profile switches and every save path.
    private const string TripHoursKey = "transport.trip_hours";
    private const string RiskWeightKey = "transport.risk_weight";
    private const string WormToggleKey = "island.premium_doubles_earthworms";

    /// <summary>Hours per haul in the Transport tab; the optimizer prices the same trip.</summary>
    public double TripHours
    {
        get => double.TryParse(LearnedPreferences?.GetValueOrDefault(TripHoursKey),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) ? hours : 1;
        set => (LearnedPreferences ??= new(StringComparer.Ordinal))[TripHoursKey] =
            value.ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>Risk weight given to a haul in the Transport tab.</summary>
    public double RiskWeight
    {
        get => double.TryParse(LearnedPreferences?.GetValueOrDefault(RiskWeightKey),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var weight) ? weight : 1;
        set => (LearnedPreferences ??= new(StringComparer.Ordinal))[RiskWeightKey] =
            value.ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Wiki prose says Premium doubles earthworms; kept off by default until that
    /// value is verified against game data.
    /// </summary>
    public bool PremiumDoublesEarthworms
    {
        get => bool.TryParse(LearnedPreferences?.GetValueOrDefault(WormToggleKey), out var on) && on;
        set => (LearnedPreferences ??= new(StringComparer.Ordinal))[WormToggleKey] =
            value ? "true" : "false";
    }

    public Dictionary<string, int> TierCaps { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> EnchantCaps { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> SpecLevels { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> LaborerCounts { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> LearnedPreferences { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Per-calculator channel overrides (keyed by module name).</summary>
    public Dictionary<string, MarketChannelPair> CalculatorChannels { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Per-calculator buy/sell city overrides (keyed by module name).</summary>
    public Dictionary<string, CityPair> CalculatorCities { get; set; } = new(StringComparer.Ordinal);
}

public sealed record ProfileState(
    AccountSettings Account,
    ObservableCollection<CharacterProfile> Characters,
    CharacterProfile? Active);

/// <summary>Identity resolved by the official gameinfo API.</summary>
public sealed record GameinfoIdentity(string Id, string Name, string? GuildName, string? AllianceName);
