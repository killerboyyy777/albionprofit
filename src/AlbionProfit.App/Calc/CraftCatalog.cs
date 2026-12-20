using System.Text.Json;
using System.Text.RegularExpressions;
using AlbionProfit.App.Data;

namespace AlbionProfit.App.Calc;

public sealed record MaterialLine(string Id, long Count, bool Refundable);

public sealed record JournalTier(double Cap, double Npc);

public sealed record EnchantRequirement(string ResourceId, long Count);

/// <summary>Static craft metadata: recipe trees, item values, focus, stations and journals.</summary>
public sealed class CraftCatalog
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex RefinedPattern = new(
        @"^T\d_(METALBAR|PLANKS|LEATHER|CLOTH|STONEBLOCK)(?:_LEVEL\d)?(?:@\d)?$",
        RegexOptions.Compiled);

    private CraftCatalog(
        IReadOnlyDictionary<string, IReadOnlyList<MaterialLine>> recipes,
        IReadOnlyDictionary<string, int> batches,
        IReadOnlyDictionary<string, double> itemValues,
        IReadOnlyDictionary<string, double> focusBase,
        IReadOnlyDictionary<string, string> specialtyCity,
        IReadOnlyDictionary<string, string> journalBranch,
        IReadOnlyDictionary<string, double> fameFactor,
        IReadOnlyDictionary<int, JournalTier> journalTiers,
        IReadOnlyDictionary<int, double> famePerResource,
        IReadOnlyDictionary<string, double> journalMin,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>> journalByCity,
        IReadOnlyDictionary<string, string> journalBranchIds,
        IReadOnlyDictionary<string, EnchantRequirement> enchantRequirements)
    {
        Recipes = recipes;
        Batches = batches;
        ItemValues = itemValues;
        FocusBase = focusBase;
        SpecialtyCity = specialtyCity;
        JournalBranch = journalBranch;
        FameFactor = fameFactor;
        JournalTiers = journalTiers;
        FamePerResource = famePerResource;
        JournalMin = journalMin;
        JournalByCity = journalByCity;
        JournalBranchIds = journalBranchIds;
        EnchantRequirements = enchantRequirements;
    }

    public IReadOnlyDictionary<string, IReadOnlyList<MaterialLine>> Recipes { get; }

    public IReadOnlyDictionary<string, int> Batches { get; }

    public IReadOnlyDictionary<string, double> ItemValues { get; }

    public IReadOnlyDictionary<string, double> FocusBase { get; }

    public IReadOnlyDictionary<string, string> SpecialtyCity { get; }

    public IReadOnlyDictionary<string, string> JournalBranch { get; }

    public IReadOnlyDictionary<string, double> FameFactor { get; }

    public IReadOnlyDictionary<int, JournalTier> JournalTiers { get; }

    public IReadOnlyDictionary<int, double> FamePerResource { get; }

    public IReadOnlyDictionary<string, double> JournalMin { get; }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>> JournalByCity { get; }

    public IReadOnlyDictionary<string, string> JournalBranchIds { get; }

    /// <summary>Runes, souls and relics needed to reach each enchanted key from the level below.</summary>
    public IReadOnlyDictionary<string, EnchantRequirement> EnchantRequirements { get; }

    /// <summary>Empty catalog so calculators can show a missing-data state offline.</summary>
    public static CraftCatalog Empty() => new(
        new Dictionary<string, IReadOnlyList<MaterialLine>>(StringComparer.Ordinal),
        new Dictionary<string, int>(StringComparer.Ordinal),
        new Dictionary<string, double>(StringComparer.Ordinal),
        new Dictionary<string, double>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, double>(StringComparer.Ordinal),
        new Dictionary<int, JournalTier>(),
        new Dictionary<int, double>(),
        new Dictionary<string, double>(StringComparer.Ordinal),
        new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, EnchantRequirement>(StringComparer.Ordinal));

    public static bool IsRefined(string itemId) => RefinedPattern.IsMatch(itemId);

    public static async Task<CraftCatalog> LoadAsync(
        DatasetRepository repository, ItemCatalog items, CancellationToken cancellationToken = default)
    {
        var recipePath = await repository.GetPathAsync(DatasetNames.Recipes, cancellationToken).ConfigureAwait(false);
        var metaPath = await repository.GetPathAsync(DatasetNames.CraftMeta, cancellationToken).ConfigureAwait(false);
        var journalPath = await repository.GetPathAsync(DatasetNames.Journals, cancellationToken).ConfigureAwait(false);

        using var recipeDoc = JsonDocument.Parse(
            await File.ReadAllTextAsync(recipePath, cancellationToken).ConfigureAwait(false));
        using var metaDoc = JsonDocument.Parse(
            await File.ReadAllTextAsync(metaPath, cancellationToken).ConfigureAwait(false));
        using var journalDoc = JsonDocument.Parse(
            await File.ReadAllTextAsync(journalPath, cancellationToken).ConfigureAwait(false));

        var recipes = new Dictionary<string, IReadOnlyList<MaterialLine>>(StringComparer.Ordinal);
        if (recipeDoc.RootElement.TryGetProperty("items", out var recipeItems))
        {
            foreach (var entry in recipeItems.EnumerateObject())
            {
                var materials = new List<MaterialLine>();
                if (entry.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var material in entry.Value.EnumerateArray())
                    {
                        if (material.ValueKind != JsonValueKind.Array || material.GetArrayLength() < 2) continue;
                        var id = material[0].GetString();
                        if (string.IsNullOrEmpty(id)) continue;
                        materials.Add(new MaterialLine(id, ReadLong(material[1]), IsRefined(id)));
                    }
                }
                recipes[entry.Name] = materials;
            }
        }

        var batches = new Dictionary<string, int>(StringComparer.Ordinal);
        if (recipeDoc.RootElement.TryGetProperty("batch", out var batchObject))
            foreach (var entry in batchObject.EnumerateObject()) batches[entry.Name] = (int)ReadLong(entry.Value);

        var values = new Dictionary<string, double>(items.ItemValues, StringComparer.Ordinal);
        var focus = new Dictionary<string, double>(StringComparer.Ordinal);
        var specialty = new Dictionary<string, string>(StringComparer.Ordinal);
        var branch = new Dictionary<string, string>(StringComparer.Ordinal);
        var fameFactor = new Dictionary<string, double>(StringComparer.Ordinal);
        if (metaDoc.RootElement.TryGetProperty("items", out var metaItems))
        {
            foreach (var entry in metaItems.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                if (TryDouble(entry.Value, "iv", out var iv)) values[entry.Name] = iv;
                if (TryDouble(entry.Value, "fc", out var fc)) focus[entry.Name] = fc;
                if (TryText(entry.Value, "bc", out var city)) specialty[entry.Name] = city;
                if (TryText(entry.Value, "jb", out var journal)) branch[entry.Name] = journal;
                if (TryDouble(entry.Value, "ff", out var factor)) fameFactor[entry.Name] = factor;
            }
        }

        var tiers = new Dictionary<int, JournalTier>();
        if (journalDoc.RootElement.TryGetProperty("tiers", out var tierObject))
            foreach (var entry in tierObject.EnumerateObject())
                if (int.TryParse(entry.Name, out var tier) && entry.Value.ValueKind == JsonValueKind.Object)
                    tiers[tier] = new JournalTier(
                        TryDouble(entry.Value, "cap", out var cap) ? cap : 0,
                        TryDouble(entry.Value, "npc", out var npc) ? npc : 0);

        var fame = new Dictionary<int, double>();
        if (journalDoc.RootElement.TryGetProperty("fpr", out var fprObject))
            foreach (var entry in fprObject.EnumerateObject())
                if (int.TryParse(entry.Name, out var tier) && entry.Value.TryGetDouble(out var value))
                    fame[tier] = value;

        var journalMin = new Dictionary<string, double>(StringComparer.Ordinal);
        var journalByCity = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal);
        if (journalDoc.RootElement.TryGetProperty("prices", out var prices))
        {
            foreach (var entry in prices.EnumerateObject())
            {
                if (TryDouble(entry.Value, "min", out var min)) journalMin[entry.Name] = min;
                if (entry.Value.TryGetProperty("by", out var by) && by.ValueKind == JsonValueKind.Object)
                {
                    var perCity = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var city in by.EnumerateObject())
                        if (city.Value.TryGetDouble(out var price)) perCity[city.Name] = price;
                    journalByCity[entry.Name] = perCity;
                }
            }
        }

        var enchantRequirements = new Dictionary<string, EnchantRequirement>(StringComparer.Ordinal);
        if (metaDoc.RootElement.TryGetProperty("items", out var enchantItems))
        {
            foreach (var entry in enchantItems.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object
                    || !entry.Value.TryGetProperty("ur", out var upgrade)
                    || upgrade.ValueKind != JsonValueKind.Array || upgrade.GetArrayLength() < 2) continue;
                var resourceId = upgrade[0].GetString();
                if (string.IsNullOrEmpty(resourceId)) continue;
                enchantRequirements[entry.Name] = new EnchantRequirement(resourceId, ReadLong(upgrade[1]));
            }
        }

        var branchIds = new Dictionary<string, string>(StringComparer.Ordinal);
        if (journalDoc.RootElement.TryGetProperty("branches", out var branches))
            foreach (var entry in branches.EnumerateObject())
                if (TryText(entry.Value, "id", out var id)) branchIds[entry.Name] = id;

        ValidateRecipeGraph(recipes);
        return new CraftCatalog(recipes, batches, values, focus, specialty, branch, fameFactor,
            tiers, fame, journalMin, journalByCity, branchIds, enchantRequirements);
    }

    private const int MaxRecipeCount = 100_000;
    private const int MaxMaterialsPerRecipe = 64;
    private const int MaxRecipeDepth = 32;

    /// <summary>Rejects poisoned recipe graphs before the DAG walk can blow up or loop.</summary>
    private static void ValidateRecipeGraph(IReadOnlyDictionary<string, IReadOnlyList<MaterialLine>> recipes)
    {
        if (recipes.Count > MaxRecipeCount)
            throw new InvalidDataException($"Recipe graph has {recipes.Count} entries; cap is {MaxRecipeCount}.");

        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);

        void Visit(string id, int depth)
        {
            if (depth > MaxRecipeDepth)
                throw new InvalidDataException($"Recipe chain for '{id}' exceeds depth {MaxRecipeDepth}.");
            if (visiting.Contains(id))
                throw new InvalidDataException($"Recipe cycle detected at '{id}'.");
            if (!done.Add(id)) return;

            if (!recipes.TryGetValue(id, out var materials)) return;
            if (materials.Count > MaxMaterialsPerRecipe)
                throw new InvalidDataException($"Recipe '{id}' has {materials.Count} inputs; cap is {MaxMaterialsPerRecipe}.");

            visiting.Add(id);
            foreach (var material in materials)
                if (recipes.ContainsKey(material.Id)) Visit(material.Id, depth + 1);
            visiting.Remove(id);
        }

        foreach (var id in recipes.Keys) Visit(id, 1);
    }

    /// <summary>
    /// Expands gear recipes but keeps refined inputs as purchased leaves: each recipe level
    /// applies its own RRR to its direct inputs. Refining marks the root's direct inputs refundable.
    /// </summary>
    public IReadOnlyList<MaterialLine> ResolveTree(string itemId, bool refining = false)
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        var refundable = new HashSet<string>(StringComparer.Ordinal);
        var stack = new HashSet<string>(StringComparer.Ordinal);

        void Visit(string id, long multiplier, bool isRoot = false, bool markInputs = false)
        {
            if (multiplier <= 0 || !stack.Add(id)) return;
            var refined = IsRefined(id);
            if (!isRoot && refined)
            {
                totals[id] = totals.GetValueOrDefault(id) + multiplier;
                refundable.Add(id);
                stack.Remove(id);
                return;
            }
            // An empty recipe is not a leaf equal to itself: storing [] means the
            // item has no known inputs, so it must not be priced or marked refundable.
            if (Recipes.TryGetValue(id, out var emptyMaterials) && emptyMaterials.Count == 0)
            {
                stack.Remove(id);
                return;
            }
            if (Recipes.TryGetValue(id, out var materials) && materials.Count > 0)
                foreach (var material in materials)
                {
                    if (markInputs) refundable.Add(material.Id);
                    Visit(material.Id, checked(multiplier * material.Count), markInputs: markInputs && !refined);
                }
            else
            {
                totals[id] = totals.GetValueOrDefault(id) + multiplier;
                if (markInputs) refundable.Add(id);
            }
            stack.Remove(id);
        }

        Visit(itemId, 1, isRoot: true, markInputs: refining);
        return totals.Select(entry => new MaterialLine(entry.Key, entry.Value,
            refundable.Contains(entry.Key) || IsRefined(entry.Key))).ToArray();
    }

    private static long ReadLong(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number when element.TryGetInt64(out var value) => value,
        JsonValueKind.String when long.TryParse(element.GetString(), out var value) => value,
        _ => 0
    };

    private static bool TryDouble(JsonElement element, string name, out double value)
    {
        value = 0;
        return element.TryGetProperty(name, out var raw) && raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out value);
    }

    private static bool TryText(JsonElement element, string name, out string value)
    {
        value = "";
        if (element.TryGetProperty(name, out var raw) && raw.ValueKind == JsonValueKind.String)
            value = raw.GetString() ?? "";
        return value.Length > 0;
    }
}
