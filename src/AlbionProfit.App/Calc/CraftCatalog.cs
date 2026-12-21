using System.Text.Json;
using System.Text.RegularExpressions;
using AlbionProfit.App.Data;

namespace AlbionProfit.App.Calc;

/// <summary>
/// One recipe edge. Refundable follows the dump's maxreturnamount: a trailing 0 means
/// the material is consumed outright and never returned by the resource return rate.
/// </summary>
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

    /// <summary>
    /// Configurable assumption: the bundled recipe map omits the T8 heal/energy batches.
    /// The sourced cooking table lists potion batches as 5 or 10, with T8 heal/energy in
    /// the 10-unit group; seed that value until the dumped recipe is confirmed in game.
    /// </summary>
    private static readonly string[] MissingCookingBatches = ["T8_POTION_HEAL", "T8_POTION_ENERGY"];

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

    /// <summary>
    /// Cooking ivs missing from craft metadata are backfilled by the ItemCatalog item
    /// values that seeded <c>values</c> above. A leftover non-positive value is removed
    /// so the calculator labels the station fee as excluded instead of fabricating one.
    /// </summary>
    private static void BackfillCookingValues(
        IDictionary<string, double> values, IEnumerable<string> cookingKeys)
    {
        foreach (var id in cookingKeys)
        {
            if (values.TryGetValue(id, out var value) && value > 0) continue;
            if (values.TryGetValue(id, out _)) values.Remove(id);
        }
    }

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
                        // A third element of 0 is @maxreturnamount=0 in the dump: that
                        // ingredient is consumed outright and gets no RRR refund.
                        var returnable = material.GetArrayLength() < 3 || ReadLong(material[2]) != 0;
                        materials.Add(new MaterialLine(id, ReadLong(material[1]), returnable));
                    }
                }
                recipes[entry.Name] = materials;
            }
        }

        var batches = new Dictionary<string, int>(StringComparer.Ordinal);
        if (recipeDoc.RootElement.TryGetProperty("batch", out var batchObject))
            foreach (var entry in batchObject.EnumerateObject()) batches[entry.Name] = (int)ReadLong(entry.Value);
        foreach (var id in MissingCookingBatches)
            if (!batches.ContainsKey(id)) batches[id] = 10;

        // Craft metadata leaves ~44 cooking keys without iv. The journal/ao-bin-dumps
        // item values already seed `values`; make the backfill explicit so a missing
        // craft iv can never hide a fee that is known from the item catalogue.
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
                // A zero iv is unknown, not free; let the seeded item value stand.
                if (TryDouble(entry.Value, "iv", out var iv) && iv > 0) values[entry.Name] = iv;
                if (TryDouble(entry.Value, "fc", out var fc)) focus[entry.Name] = fc;
                if (TryText(entry.Value, "bc", out var city)) specialty[entry.Name] = city;
                if (TryText(entry.Value, "jb", out var journal)) branch[entry.Name] = journal;
                if (TryDouble(entry.Value, "ff", out var factor)) fameFactor[entry.Name] = factor;
            }
        }

        BackfillCookingValues(values, batches.Keys);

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
    /// Expands gear recipes but keeps refined inputs as purchased leaves. Every ingredient
    /// carries the dump's maxreturnamount flag, so cooking ingredients get RRR just like
    /// refined ones while a trailing 0 (artefacts, tokens, avalonian energy) never does.
    /// A material used both ways is marked non-refundable for the whole line: crediting
    /// RRR on a non-returnable unit would overstate profit.
    /// </summary>
    public IReadOnlyList<MaterialLine> ResolveTree(string itemId, bool refining = false)
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        var returnableCounts = new Dictionary<string, long>(StringComparer.Ordinal);
        var stack = new HashSet<string>(StringComparer.Ordinal);

        void Add(string id, long count, bool returnable)
        {
            totals[id] = totals.GetValueOrDefault(id) + count;
            if (returnable) returnableCounts[id] = returnableCounts.GetValueOrDefault(id) + count;
        }

        void Visit(string id, long multiplier, bool returnable, bool isRoot = false, bool markInputs = false)
        {
            if (multiplier <= 0 || !stack.Add(id)) return;
            var refined = IsRefined(id);
            var effective = returnable || markInputs;
            if (!isRoot && refined)
            {
                Add(id, multiplier, effective);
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
                    Visit(material.Id, checked(multiplier * material.Count), material.Refundable,
                        markInputs: markInputs && !refined);
            else
                Add(id, multiplier, effective);
            stack.Remove(id);
        }

        Visit(itemId, 1, returnable: true, isRoot: true, markInputs: refining);
        return totals
            .Select(entry => new MaterialLine(entry.Key, entry.Value,
                returnableCounts.TryGetValue(entry.Key, out var count) && count == entry.Value))
            .ToArray();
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
