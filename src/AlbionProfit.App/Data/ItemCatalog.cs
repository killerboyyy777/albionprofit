using System.Text.Json;
using System.Text.Json.Serialization;

namespace AlbionProfit.App.Data;

public sealed record ItemInfo(
    string Id,
    string Name,
    string? Category,
    int Tier,
    int Enchantment,
    double ItemValue);

public sealed record Recipe(string ItemId, IReadOnlyDictionary<string, int> Materials);

/// <summary>
/// Static item metadata: ao-bin-dumps names and world zones, plus item values and
/// recipes from the MIT-licensed Albion Journal dataset.
/// </summary>
public sealed class ItemCatalog
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static readonly int[] EnchantmentTiers = [4, 5, 6, 7, 8];

    /// <summary>@1..@3 ids are enchantment levels even when the journal item has no metadata.</summary>
    private static int InferEnchantment(string id)
    {
        var at = id.LastIndexOf('@');
        return at >= 0 && at < id.Length - 1
            && int.TryParse(id.AsSpan(at + 1), out var enchantment)
            && enchantment is >= 1 and <= 3
                ? enchantment
                : 0;
    }

    private readonly IReadOnlyDictionary<string, Dictionary<string, string>> _names;

    private ItemCatalog(
        IReadOnlyDictionary<string, ItemInfo> items,
        IReadOnlyDictionary<string, Recipe> recipes,
        IReadOnlyDictionary<string, double> itemValues,
        IReadOnlyList<string> marketableIds,
        IReadOnlyList<string> worldZones,
        IReadOnlyDictionary<string, Dictionary<string, string>> names)
    {
        Items = items;
        Recipes = recipes;
        ItemValues = itemValues;
        MarketableIds = marketableIds;
        WorldZones = worldZones;
        _names = names;
    }

    /// <summary>Empty catalog so the shell can start when dataset download fails.</summary>
    public static ItemCatalog Empty() => new(
        new Dictionary<string, ItemInfo>(StringComparer.Ordinal),
        new Dictionary<string, Recipe>(StringComparer.Ordinal),
        new Dictionary<string, double>(StringComparer.Ordinal),
        [], [], new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal));

    public IReadOnlyDictionary<string, ItemInfo> Items { get; }

    public IReadOnlyDictionary<string, Recipe> Recipes { get; }

    public IReadOnlyDictionary<string, double> ItemValues { get; }

    /// <summary>Universe for a full market snapshot: known items with a market value, minus bound tokens.</summary>
    public IReadOnlyList<string> MarketableIds { get; }

    public IReadOnlyList<string> WorldZones { get; }

    public string GetName(string id, string locale = "EN-US") =>
        _names.TryGetValue(id, out var names) && names.TryGetValue(locale, out var localized)
            && !string.IsNullOrWhiteSpace(localized)
            ? localized
            : Items.TryGetValue(id, out var item) ? item.Name : id;

    public static async Task<ItemCatalog> LoadAsync(DatasetRepository repository, CancellationToken cancellationToken = default)
    {
        var itemsPath = await repository.GetPathAsync(DatasetNames.Items, cancellationToken).ConfigureAwait(false);
        var worldPath = await repository.GetPathAsync(DatasetNames.World, cancellationToken).ConfigureAwait(false);
        var journalPath = await repository.GetPathAsync(DatasetNames.JournalItems, cancellationToken).ConfigureAwait(false);

        var aoItems = Deserialize<List<AoItem>>(await File.ReadAllTextAsync(itemsPath, cancellationToken).ConfigureAwait(false))
                      ?? [];
        var world = Deserialize<List<AoZone>>(await File.ReadAllTextAsync(worldPath, cancellationToken).ConfigureAwait(false))
                    ?? [];
        var journal = Deserialize<JournalDataset>(await File.ReadAllTextAsync(journalPath, cancellationToken).ConfigureAwait(false))
                      ?? new JournalDataset();

        var names = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var item in aoItems)
        {
            if (!string.IsNullOrEmpty(item.UniqueName) && item.LocalizedNames is not null)
                names[item.UniqueName] = item.LocalizedNames;
        }

        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        if (journal.ResVal is not null)
            foreach (var (id, value) in journal.ResVal) values[id] = value;

        var recipes = new Dictionary<string, Recipe>(StringComparer.Ordinal);
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        var byId = new Dictionary<string, JournalItem>(StringComparer.Ordinal);

        void AddJournalItem(JournalItem item)
        {
            if (string.IsNullOrEmpty(item.Id)) return;
            candidates.Add(item.Id);
            byId[item.Id] = item;
            if (item.Iv is { } value) values[item.Id] = value;
            if (item.Mats is { Count: > 0 }) recipes[item.Id] = new Recipe(item.Id, item.Mats);
        }

        foreach (var item in journal.Items ?? []) AddJournalItem(item);

        // The consumables list mixes plain ids with full item objects.
        foreach (var element in journal.Consumables ?? [])
        {
            if (element.ValueKind == JsonValueKind.String)
                candidates.Add(element.GetString() ?? "");
            else if (element.ValueKind == JsonValueKind.Object)
                AddJournalItem(ParseJournalItem(element));
        }

        foreach (var id in journal.Artefacts ?? []) candidates.Add(id);
        foreach (var id in journal.RawIds ?? []) candidates.Add(id);
        foreach (var id in journal.FarmIds ?? []) candidates.Add(id);
        // Enchanting and the island calculators need these prices even though the
        // journal dataset does not list them as craft candidates.
        foreach (var tier in EnchantmentTiers)
        {
            candidates.Add($"T{tier}_RUNE");
            candidates.Add($"T{tier}_SOUL");
            candidates.Add($"T{tier}_RELIC");
        }
        foreach (var id in values.Keys) candidates.Add(id);
        foreach (var materials in recipes.Values)
            foreach (var id in materials.Materials.Keys) candidates.Add(id);

        var bound = new HashSet<string>(journal.ExtraMatIds ?? [], StringComparer.Ordinal);
        var known = new HashSet<string>(names.Keys, StringComparer.Ordinal);
        var marketable = candidates
            .Where(id => known.Contains(id) && !bound.Contains(id))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        var info = new Dictionary<string, ItemInfo>(StringComparer.Ordinal);
        foreach (var id in marketable)
        {
            byId.TryGetValue(id, out var item);
            info[id] = new ItemInfo(
                id,
                names[id].TryGetValue("EN-US", out var english) && !string.IsNullOrWhiteSpace(english) ? english
                    : item?.En ?? id,
                item?.Category,
                item?.Tier ?? InferTier(id),
                item?.Enchantment ?? InferEnchantment(id),
                values.GetValueOrDefault(id));
        }

        return new ItemCatalog(
            info,
            recipes,
            values,
            marketable,
            world.Select(zone => zone.UniqueName).Where(name => !string.IsNullOrEmpty(name)).ToArray(),
            names);
    }

    private static JournalItem ParseJournalItem(JsonElement element)
    {
        var item = new JournalItem();
        if (element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            item.Id = id.GetString() ?? "";
        if (element.TryGetProperty("tier", out var tier) && tier.ValueKind == JsonValueKind.Number)
            item.Tier = tier.GetInt32();
        if (element.TryGetProperty("ench", out var ench) && ench.ValueKind == JsonValueKind.Number)
            item.Enchantment = ench.GetInt32();
        if (element.TryGetProperty("cat", out var cat) && cat.ValueKind == JsonValueKind.String)
            item.Category = cat.GetString();
        if (element.TryGetProperty("en", out var en) && en.ValueKind == JsonValueKind.String)
            item.En = en.GetString();
        if (element.TryGetProperty("iv", out var iv) && iv.ValueKind == JsonValueKind.Number)
            item.Iv = iv.GetDouble();
        if (element.TryGetProperty("mats", out var mats) && mats.ValueKind == JsonValueKind.Object)
        {
            item.Mats = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var material in mats.EnumerateObject())
                if (material.Value.ValueKind == JsonValueKind.Number)
                    item.Mats[material.Name] = material.Value.GetInt32();
        }
        return item;
    }

    private static int InferTier(string id)
    {
        var index = id.IndexOf('T', StringComparison.Ordinal);
        return index >= 0 && index + 1 < id.Length && char.IsDigit(id[index + 1])
            ? id[index + 1] - '0'
            : 0;
    }

    private static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Json);

    private sealed class AoItem
    {
        [JsonPropertyName("UniqueName")] public string UniqueName { get; set; } = "";

        [JsonPropertyName("LocalizedNames")] public Dictionary<string, string>? LocalizedNames { get; set; }
    }

    private sealed class AoZone
    {
        [JsonPropertyName("UniqueName")] public string UniqueName { get; set; } = "";
    }

    private sealed class JournalDataset
    {
        [JsonPropertyName("items")] public List<JournalItem>? Items { get; set; }

        [JsonPropertyName("resval")] public Dictionary<string, double>? ResVal { get; set; }

        [JsonPropertyName("arts")] public List<string>? Artefacts { get; set; }

        [JsonPropertyName("rawIds")] public List<string>? RawIds { get; set; }

        [JsonPropertyName("cons")] public List<JsonElement>? Consumables { get; set; }

        [JsonPropertyName("extraMatIds")] public List<string>? ExtraMatIds { get; set; }

        [JsonPropertyName("farmIds")] public List<string>? FarmIds { get; set; }
    }

    private sealed class JournalItem
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";

        [JsonPropertyName("tier")] public int Tier { get; set; }

        [JsonPropertyName("ench")] public int Enchantment { get; set; }

        [JsonPropertyName("cat")] public string? Category { get; set; }

        [JsonPropertyName("en")] public string? En { get; set; }

        [JsonPropertyName("mats")] public Dictionary<string, int>? Mats { get; set; }

        [JsonPropertyName("iv")] public double? Iv { get; set; }
    }
}
