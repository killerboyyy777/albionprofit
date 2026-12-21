using AlbionProfit.App.Calc;

namespace AlbionProfit.App.Profile;

/// <summary>
/// One gate for reads and mutations of the live profile graph. Capture handlers run on
/// the event-bus pump while the UI edits the very same <see cref="CharacterProfile"/>
/// instances; enumerating a collection or serializing a dictionary while the other side
/// writes it can throw. Everything that can race goes through this helper, and anything
/// that must cross a thread boundary is handed a detached snapshot instead of the live
/// object.
/// </summary>
public static class ProfileStateAccess
{
    private static readonly object Gate = new();

    // A plain lock cannot span an await, but character saves are whole-row upserts:
    // a detached snapshot taken before a concurrent save can overwrite that save's
    // edits (e.g. a capture storage snapshot clobbering a later Profile-tab
    // TierCaps/Spec save). One semaphore serializes mutation, snapshot and save for
    // every caller so the next save's snapshot always includes the previous one's edits.
    private static readonly SemaphoreSlim SaveGate = new(1, 1);

    /// <summary>
    /// Runs a mutation+snapshot+save sequence under one gate. Every character save goes
    /// through here, so a stale whole-row snapshot cannot interleave with another save.
    /// </summary>
    public static async Task SerializeSaveAsync(Func<Task> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await SaveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await operation().ConfigureAwait(false);
        }
        finally
        {
            SaveGate.Release();
        }
    }

    /// <summary>Runs a mutation while holding the shared profile gate.</summary>
    public static void Apply(Action mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        lock (Gate) mutation();
    }

    /// <summary>Runs a read while holding the shared profile gate.</summary>
    public static T Read<T>(Func<T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        lock (Gate) return read();
    }

    public static CharacterProfile? Find(ProfileState state, string name) => Read(() =>
        state.Characters.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal)));

    /// <summary>Locked balance fallback used by the history store on the capture pump.</summary>
    public static long MaterialOnHand(ProfileState state, string character, string itemId) => Read(() =>
        state.Characters.FirstOrDefault(c => string.Equals(c.Name, character, StringComparison.Ordinal))
            ?.MaterialsOnHand.GetValueOrDefault(itemId) ?? 0);

    /// <summary>
    /// Mutates a named character under the gate and returns a detached copy. The copy is
    /// what callers persist: serializing the live object after releasing the gate can race
    /// with a later UI edit and save a stale or half-updated value.
    /// </summary>
    public static CharacterProfile? UpdateAndSnapshot(ProfileState state, string name,
        Action<CharacterProfile> mutate)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(mutate);
        lock (Gate)
        {
            var character = state.Characters.FirstOrDefault(c =>
                string.Equals(c.Name, name, StringComparison.Ordinal));
            if (character is null) return null;
            mutate(character);
            return CloneLocked(character);
        }
    }

    /// <summary>Mutates under the gate, then snapshots, for UI edits that must be saved.</summary>
    public static CharacterProfile SnapshotAfter(CharacterProfile character, Action mutate)
    {
        ArgumentNullException.ThrowIfNull(character);
        ArgumentNullException.ThrowIfNull(mutate);
        lock (Gate)
        {
            mutate();
            return CloneLocked(character);
        }
    }

    public static CharacterProfile Snapshot(CharacterProfile character)
    {
        ArgumentNullException.ThrowIfNull(character);
        lock (Gate) return CloneLocked(character);
    }

    /// <summary>Consistent, detached view of every character for background enumeration.</summary>
    public static IReadOnlyList<CharacterProfile> SnapshotCharacters(ProfileState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (Gate) return state.Characters.Select(CloneLocked).ToArray();
    }

    /// <summary>Active character resolved and copied under one lock, for pump-side work.</summary>
    public static CharacterProfile? SnapshotActive(ProfileState state, string? currentName)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (Gate)
        {
            var active = !string.IsNullOrEmpty(currentName)
                ? state.Characters.FirstOrDefault(c => string.Equals(c.Name, currentName, StringComparison.Ordinal))
                : state.Active;
            return active is null ? null : CloneLocked(active);
        }
    }

    private static CharacterProfile CloneLocked(CharacterProfile source) => new()
    {
        Name = source.Name,
        PlayerId = source.PlayerId,
        Premium = source.Premium,
        WalletSilver = source.WalletSilver,
        MaterialsOnHand = new Dictionary<string, long>(source.MaterialsOnHand, StringComparer.Ordinal),
        OnlyAffordable = source.OnlyAffordable,
        Filters = CloneLocked(source.Filters),
        FocusPool = source.FocusPool,
        City = source.City,
        Budget = source.Budget,
        CarryWeight = source.CarryWeight,
        IslandSize = source.IslandSize,
        TierCaps = new Dictionary<string, int>(source.TierCaps, StringComparer.Ordinal),
        EnchantCaps = new Dictionary<string, int>(source.EnchantCaps, StringComparer.Ordinal),
        SpecLevels = new Dictionary<string, int>(source.SpecLevels, StringComparer.Ordinal),
        LaborerCounts = new Dictionary<string, int>(source.LaborerCounts, StringComparer.Ordinal),
        LearnedPreferences = new Dictionary<string, string>(source.LearnedPreferences, StringComparer.Ordinal),
        CalculatorChannels = new Dictionary<string, MarketChannelPair>(source.CalculatorChannels, StringComparer.Ordinal),
        CalculatorCities = new Dictionary<string, CityPair>(source.CalculatorCities, StringComparer.Ordinal)
    };

    private static DoabilityFilters CloneLocked(DoabilityFilters filters) => new()
    {
        Master = filters.Master,
        Affordability = filters.Affordability,
        CraftMastery = filters.CraftMastery,
        RefineMastery = filters.RefineMastery,
        MaterialsVsMoney = filters.MaterialsVsMoney,
        CarryWeight = filters.CarryWeight,
        IslandSize = filters.IslandSize,
        LaborerSlots = filters.LaborerSlots
    };
}
