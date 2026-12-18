namespace AlbionProfit.App.Profile;

/// <summary>Settings shared by every character on the account.</summary>
public sealed class AccountSettings
{
    public string Server { get; set; } = "europe";

    public bool Premium { get; set; }

    public double DefaultTaxRate { get; set; } = 0.08;
}

/// <summary>Per-character settings. Account-wide values live in <see cref="AccountSettings"/>.</summary>
public sealed class CharacterProfile
{
    public static readonly string[] Categories =
        ["weapons", "armor", "refining", "crafting", "gathering", "consumables", "island"];

    public string Name { get; set; } = "";

    /// <summary>Optional gameinfo id used to reconcile capture events with a character.</summary>
    public string PlayerId { get; set; } = "";

    public int FocusPool { get; set; } = 30_000;

    public string City { get; set; } = "Bridgewatch";

    public double Budget { get; set; } = 1_000_000;

    public double CarryWeight { get; set; } = 400;

    public int IslandSize { get; set; } = 1;

    public Dictionary<string, int> TierCaps { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> EnchantCaps { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> SpecLevels { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> LaborerCounts { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> LearnedPreferences { get; set; } = new(StringComparer.Ordinal);
}

public sealed record ProfileState(
    AccountSettings Account,
    IReadOnlyList<CharacterProfile> Characters,
    CharacterProfile? Active);

/// <summary>Identity resolved by the official gameinfo API.</summary>
public sealed record GameinfoIdentity(string Id, string Name, string? GuildName, string? AllianceName);
