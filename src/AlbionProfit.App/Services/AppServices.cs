using System.Net.Http;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;

namespace AlbionProfit.App.Services;

/// <summary>Simple in-process service locator: the WPF views call these services directly.</summary>
public static class AppServices
{
    private static IReadOnlyList<string> _hotSet = [];

    public static string CacheDirectory { get; private set; } = "";

    public static string StoreDirectory { get; private set; } = "";

    public static MarketStore Market { get; private set; } = null!;

    public static AodpClient Aodp { get; private set; } = null!;

    public static SnapshotService Snapshots { get; private set; } = null!;

    public static ItemCatalog Catalog { get; private set; } = null!;

    public static ProfileStore Profiles { get; private set; } = null!;

    public static JournalStore Journal { get; private set; } = null!;

    public static ProfileState ProfileState { get; private set; } = null!;

    public static ProfileViewModel ProfileViewModel { get; private set; } = null!;

    public static CharacterSessionTracker Sessions { get; private set; } = null!;

    public static AccountSettings Account => ProfileState.Account;

    public static CharacterProfile? ActiveCharacter =>
        Sessions?.CurrentCharacter is { Length: > 0 } name
            ? ProfileState.Characters.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
            : ProfileState.Active;

    public static IReadOnlyList<string> CurrentHotSet => _hotSet;

    /// <summary>Hot-set provider passed to SnapshotService; always follows the active character.</summary>
    public static Func<CancellationToken, Task<IReadOnlyList<string>>> HotSetProvider =>
        _ => Task.FromResult(_hotSet);

    public static async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        CacheDirectory = Path.Combine(AppContext.BaseDirectory, "cache");
        StoreDirectory = Path.Combine(AppContext.BaseDirectory, "store");
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(StoreDirectory);

        Market = new MarketStore(Path.Combine(CacheDirectory, "market.db"));
        Journal = new JournalStore(Path.Combine(StoreDirectory, "journal.db"));
        var time = new SystemTimeSource();
        var aodpOptions = new AodpOptions();
        Aodp = new AodpClient(
            AodpClient.CreateHttpClient(aodpOptions),
            Market,
            new AodpRateLimiter(time, aodpOptions.RequestsPerMinute, aodpOptions.RequestsPerFiveMinutes),
            time,
            aodpOptions);

        Catalog = await ItemCatalog.LoadAsync(new DatasetRepository(new HttpClient()), cancellationToken)
            .ConfigureAwait(true);

        Profiles = new ProfileStore(Path.Combine(StoreDirectory, "profile.db"));
        ProfileState = await Profiles.LoadStateAsync(cancellationToken).ConfigureAwait(true);
        var identityResolver = new GameinfoIdentityResolver(new HttpClient(), "https://gameinfo.albiononline.com/api/gameinfo");
        ProfileViewModel = new ProfileViewModel(Profiles, ProfileState, identityResolver);

        Snapshots = new SnapshotService(Aodp, Market, time, new SnapshotOptions { Server = Account.Server });

        Sessions = new CharacterSessionTracker(Profiles, ProfileViewModel, Journal, RefreshHotSet);
        await Sessions.StartWithCharacterAsync(ActiveCharacter?.Name ?? "").ConfigureAwait(true);
        RefreshHotSet();
    }

    private static void RefreshHotSet()
    {
        var active = ActiveCharacter;
        _hotSet = active is null
            ? []
            : ProfileHotSet.Derive(Catalog, active, 250);
    }

    /// <summary>Seam for the ported capture: auto-switch uses detected, manual selection does not.</summary>
    public static void OnCharacterDetected(string characterName) => Sessions.DetectedChange(characterName);
}
