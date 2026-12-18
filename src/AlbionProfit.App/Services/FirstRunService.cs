using System.Text.Json;

namespace AlbionProfit.App.Services;

/// <summary>First-start flag, short note and bounded snapshot bootstrap.</summary>
public sealed class FirstRunService
{
    public const string Note =
        "AlbionProfit starts on the Europe server. Live capture, game-lifecycle automation " +
        "and login startup are opt-in in Settings. Prices come from the public AODP feed.";

    private readonly string _flagPath;
    private readonly Func<CancellationToken, Task<int>> _bootstrap;

    public FirstRunService(string flagPath, Func<CancellationToken, Task<int>> bootstrap)
    {
        _flagPath = flagPath;
        _bootstrap = bootstrap ?? throw new ArgumentNullException(nameof(bootstrap));
    }

    public bool IsFirstRun => !File.Exists(_flagPath);

    /// <summary>Small bundled item list for the first snapshot when offline or before full datasets exist.</summary>
    public static IReadOnlyList<string> SeedItems(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "seeds", "bootstrap-items.json");
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public async Task<int> BootstrapAsync(CancellationToken cancellationToken = default)
    {
        if (!IsFirstRun) return 0;
        var written = await _bootstrap(cancellationToken).ConfigureAwait(false);
        using var _ = File.Create(_flagPath);
        return written;
    }

    public void Dismiss()
    {
        if (!IsFirstRun) return;
        using var _ = File.Create(_flagPath);
    }
}
