using System.Net.Http;

namespace AlbionProfit.App.Data;

public static class DatasetNames
{
    public const string Items = "ao-items.json";
    public const string World = "ao-world.json";
    public const string JournalItems = "journal-items.json";
    public const string Recipes = "recipes.json";
    public const string CraftMeta = "craftmeta.json";
    public const string Journals = "journals.json";
}

/// <summary>Local cache of the static datasets. Missing files are downloaded once.</summary>
public sealed class DatasetOptions
{
    public string DataDirectory { get; set; } = ResolveDataDirectory();

    public IReadOnlyDictionary<string, string> Sources { get; set; } = new Dictionary<string, string>
    {
        [DatasetNames.Items] =
            "https://raw.githubusercontent.com/ao-data/ao-bin-dumps/master/formatted/items.json",
        [DatasetNames.World] =
            "https://raw.githubusercontent.com/ao-data/ao-bin-dumps/master/formatted/world.json",
        [DatasetNames.JournalItems] =
            "https://raw.githubusercontent.com/VAnatoliyV/albion-craft-profit/master/items.json",
        [DatasetNames.Recipes] = "https://albionsnipe.com/feed/recipes.json",
        [DatasetNames.CraftMeta] = "https://albionsnipe.com/feed/craftmeta.json",
        [DatasetNames.Journals] = "https://albionsnipe.com/feed/journals.json"
    };

    private static string ResolveDataDirectory()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var directory = new DirectoryInfo(start);
            while (directory is not null)
            {
                var candidate = Path.Combine(directory.FullName, "data");
                // Prefer a directory that actually has datasets; output folders only carry seeds.
                if (File.Exists(Path.Combine(candidate, DatasetNames.Items))
                    || File.Exists(Path.Combine(candidate, DatasetNames.JournalItems)))
                    return candidate;
                directory = directory.Parent;
            }
        }
        return Path.Combine(AppContext.BaseDirectory, "data");
    }
}

public sealed class DatasetRepository
{
    private readonly HttpClient _http;
    private readonly DatasetOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DatasetRepository(HttpClient http, DatasetOptions? options = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options ?? new DatasetOptions();
    }

    /// <summary>Returns the local path, downloading it only when it is missing or empty.</summary>
    public async Task<string> GetPathAsync(string fileName, CancellationToken cancellationToken = default)
    {
        if (!_options.Sources.TryGetValue(fileName, out var source))
            throw new ArgumentException($"No source is configured for dataset '{fileName}'.", nameof(fileName));

        var path = Path.Combine(_options.DataDirectory, fileName);
        if (IsUsable(path)) return path;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsUsable(path)) return path; // another caller downloaded it while we waited

            var json = await _http.GetStringAsync(source, cancellationToken).ConfigureAwait(false);
            using (System.Text.Json.JsonDocument.Parse(json)) { } // reject HTML error pages and corrupt JSON
            Directory.CreateDirectory(_options.DataDirectory);
            var temporary = path + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, json, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, path, true);
            }
            catch
            {
                TryDelete(temporary);
                throw;
            }
            return path;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* best effort cleanup */ }
    }

    private static bool IsUsable(string path)
    {
        try
        {
            return new FileInfo(path).Exists && new FileInfo(path).Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
