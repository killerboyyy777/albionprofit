using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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

    public bool VerifyHashes { get; set; } = true;

    /// <summary>Hard cap for a single dataset download (the items dump is ~23 MB).</summary>
    public long MaxDownloadBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>Per-attempt timeout for one dataset download, including its body stream.</summary>
    public TimeSpan DownloadTimeout { get; set; } = TimeSpan.FromMinutes(2);

    internal const string HashManifestName = "datasets.sha256";

    internal static readonly string AppDataDirectory = ResolveDataDirectory();

    // Baked-in copy of the shipped manifest, used only when datasets.sha256 cannot be
    // read (for example a test that injects its own files). A regression test keeps it
    // identical to the manifest so there is still a single authoritative list of hashes.
    internal static readonly IReadOnlyDictionary<string, string> BakedInHashes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DatasetNames.Items] = "06f2b8845f2a72683feb5c7c7229a2c7a6a57eefa71ba7af80d3a4d9b320fdcb",
            [DatasetNames.World] = "bcca8d2ce89398bdeb312c8ac27cbaf52523e66f94c63dcf31ae23a0a51ce1a9",
            [DatasetNames.JournalItems] = "2d643c1c406a005e8e7002f4c055b8d16dc8aa76fc40da8e7d96491a7fa543da",
            [DatasetNames.Recipes] = "7896bb12de0bfae393d199c9d30a430d997111d87cac59cce17a450c6b948676",
            [DatasetNames.CraftMeta] = "f57f0401d43f53ece0cf0d72c0453260d02f3f784c88e7c57046f71d7902b6ff",
            [DatasetNames.Journals] = "b67b5e5e935ed7161aa992ce02813a8d6892d09c4941b9655db7d2f5ae04241a"
        };

    private static IReadOnlyDictionary<string, string>? _expectedHashes;

    /// <summary>
    /// Expected hashes read from the shipped datasets.sha256 manifest (the single source
    /// of truth), falling back to <see cref="BakedInHashes"/> only if it is unreadable.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ExpectedHashes =>
        _expectedHashes ??= LoadManifestHashes(AppDataDirectory) ?? BakedInHashes;

    /// <summary>Parses a sha256sum-style "hash  filename" manifest; null when unusable.</summary>
    internal static IReadOnlyDictionary<string, string>? LoadManifestHashes(string dataDirectory)
    {
        var manifest = Path.Combine(dataDirectory, HashManifestName);
        if (!File.Exists(manifest)) return null;
        try
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(manifest))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#') continue;
                var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                var hash = parts[0];
                var name = parts[^1];
                if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) continue;
                result[name] = hash.ToLowerInvariant();
            }
            return result.Count == 0 ? null : result;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public IReadOnlyDictionary<string, string> Sources { get; set; } = new Dictionary<string, string>
    {
        // Pinned to immutable commits so a moving branch cannot swap the data under us.
        [DatasetNames.Items] =
            "https://raw.githubusercontent.com/ao-data/ao-bin-dumps/d277a5cf8a76535f1dccadbf35b36350ae2665aa/formatted/items.json",
        [DatasetNames.World] =
            "https://raw.githubusercontent.com/ao-data/ao-bin-dumps/d277a5cf8a76535f1dccadbf35b36350ae2665aa/formatted/world.json",
        [DatasetNames.JournalItems] =
            "https://raw.githubusercontent.com/VAnatoliyV/albion-craft-profit/3f61cc9106c4598d5727717a171ab3b3db7d2732/items.json",
        [DatasetNames.Recipes] = "https://albionsnipe.com/feed/recipes.json",
        [DatasetNames.CraftMeta] = "https://albionsnipe.com/feed/craftmeta.json",
        [DatasetNames.Journals] = "https://albionsnipe.com/feed/journals.json"
    };

    /// <summary>Only application-owned locations are trusted; the working directory is not.</summary>
    private static string ResolveDataDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "data");
            if (File.Exists(Path.Combine(candidate, DatasetNames.Items))
                || File.Exists(Path.Combine(candidate, DatasetNames.JournalItems)))
                return candidate;
            directory = directory.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "data");
    }
}

/// <summary>Local cache of the static datasets with size limits and hash verification.</summary>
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

    /// <summary>Returns the local path, downloading it only when it is missing, empty or corrupt.</summary>
    public async Task<string> GetPathAsync(string fileName, CancellationToken cancellationToken = default)
    {
        if (!_options.Sources.TryGetValue(fileName, out var source))
            throw new ArgumentException($"No source is configured for dataset '{fileName}'.", nameof(fileName));

        var path = Path.Combine(_options.DataDirectory, fileName);
        // Hashes protect the app-owned dataset folder; explicit override directories are
        // test/stub locations and are intentionally not hash-gated.
        var manifestHash = DatasetOptions.ExpectedHashes.TryGetValue(fileName, out var hash) ? hash : null;
        var verify = _options.VerifyHashes
                     && manifestHash is not null
                     && string.Equals(Path.GetFullPath(_options.DataDirectory),
                         Path.GetFullPath(DatasetOptions.AppDataDirectory), StringComparison.OrdinalIgnoreCase);
        var expectedHash = verify ? manifestHash : null;
        if (IsUsable(path, expectedHash)) return path;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsUsable(path, expectedHash)) return path;

            var bytes = await DownloadVerifiedAsync(source, expectedHash, fileName, cancellationToken)
                .ConfigureAwait(false);

            Directory.CreateDirectory(_options.DataDirectory);
            var temporary = path + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Downloads with a hard per-attempt timeout and retries once, within this call, for
    /// transient failures including a hash mismatch or a corrupt/HTML body.
    /// </summary>
    internal async Task<byte[]> DownloadVerifiedAsync(string source, string? expectedHash,
        string fileName, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var bytes = await DownloadAsync(source, cancellationToken).ConfigureAwait(false);
                if (expectedHash is not null)
                {
                    var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    if (!string.Equals(actual, expectedHash, StringComparison.Ordinal))
                        throw new InvalidDataException($"Dataset '{fileName}' failed SHA-256 verification.");
                }
                using (JsonDocument.Parse(Encoding.UTF8.GetString(bytes))) { } // reject HTML error pages / corrupt JSON
                return bytes;
            }
            catch (Exception exception) when (attempt == 0
                                              && !cancellationToken.IsCancellationRequested
                                              && IsTransient(exception))
            {
                // One automatic retry inside this same call, before throwing.
            }
        }
    }

    private static bool IsTransient(Exception exception) =>
        exception is HttpRequestException
            or InvalidDataException
            or JsonException
            or TimeoutException
            or OperationCanceledException;

    private async Task<byte[]> DownloadAsync(string source, CancellationToken cancellationToken)
    {
        // HttpClient.Timeout stops applying after ResponseHeadersRead, so a linked CTS
        // bounds both the headers and the (possibly stalled) body stream.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(_options.DownloadTimeout);
        var deadline = linked.Token;

        using var response = await _http.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, deadline)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length && length > _options.MaxDownloadBytes)
            throw new InvalidDataException($"Dataset response of {length} bytes exceeds the download cap.");

        await using var stream = await response.Content.ReadAsStreamAsync(deadline).ConfigureAwait(false);
        await using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, deadline).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > _options.MaxDownloadBytes)
                throw new InvalidDataException($"Dataset response exceeds the {_options.MaxDownloadBytes} byte cap.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* best effort cleanup */ }
    }

    private static bool IsUsable(string path, string? expectedHash)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length == 0 || file.Length > 256L * 1024 * 1024) return false;
            if (expectedHash is null) return true;
            using var stream = file.OpenRead();
            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            return string.Equals(actual, expectedHash, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }
}
