using System.Net.Http;
using System.Text.Json;

namespace AlbionProfit.App.Profile;

/// <summary>Resolves a character name to an official gameinfo identity when available.</summary>
public interface IGameinfoIdentityResolver
{
    Task<GameinfoIdentity?> ResolveAsync(string characterName, CancellationToken cancellationToken = default);
}

public sealed class GameinfoIdentityResolver : IGameinfoIdentityResolver
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public GameinfoIdentityResolver(HttpClient http, string baseUrl = "https://gameinfo.albiononline.com/api/gameinfo")
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _baseUrl = baseUrl.TrimEnd('/');
    }

    public async Task<GameinfoIdentity?> ResolveAsync(
        string characterName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(characterName)) return null;

        var url = $"{_baseUrl}/search?q={Uri.EscapeDataString(characterName)}";
        using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("players", out var players)
            || players.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var player in players.EnumerateArray())
        {
            if (!player.TryGetProperty("Name", out var nameElement)
                || !string.Equals(nameElement.GetString(), characterName, StringComparison.OrdinalIgnoreCase))
                continue;

            return new GameinfoIdentity(
                player.TryGetProperty("Id", out var id) ? id.GetString() ?? "" : "",
                nameElement.GetString() ?? characterName,
                player.TryGetProperty("GuildName", out var guild) ? guild.GetString() : null,
                player.TryGetProperty("AllianceName", out var alliance) ? alliance.GetString() : null);
        }

        return null;
    }
}
