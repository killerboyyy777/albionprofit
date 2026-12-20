using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Capture.PhotonPackageParser;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Wave 4 fixes: culture-invariant parsing, bounded mail cache, one version, no test-time log writes.</summary>
public sealed class Wave4ParsingTests
{
    private static readonly MethodInfo OnResponseMethod =
        typeof(PhotonParser).GetMethod("OnResponse", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found.");
            return dir.FullName;
        }
    }

    private static void InCommaDecimalCulture(Action action)
    {
        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            // de-DE formats 1.5 as "1,5"; the old ToString()/InvariantCulture pair read that as 15.
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");
            action();
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    // 13: non-string Photon values must be rendered with the invariant culture.

    [Fact]
    public void ValueTextRendersNumbersWithInvariantCulture()
    {
        InCommaDecimalCulture(() =>
        {
            Assert.Equal("1.5", ValueText.Decode(1.5d));
            Assert.Equal("1500", ValueText.Decode(1500L));
            Assert.Equal("abc", ValueText.Decode("abc"));
            Assert.Equal("hi", ValueText.Decode(new byte[] { 104, 105 }));
        });
    }

    [Fact]
    public void HistoryParsersDoNotReadCommaDecimalsAsThousands()
    {
        InCommaDecimalCulture(() =>
        {
            var fraction = new Dictionary<byte, object>
            {
                [1] = "bank", [4] = "T4_WOOD", [5] = 1.5d, [6] = "Bridgewatch"
            };
            // A non-integral quantity is rejected, not misread as fifteen.
            Assert.Null(StorageEventParser.ParseItemDelta(fraction));

            var whole = new Dictionary<byte, object> { [4] = "T4_WOOD", [5] = 12L };
            var delta = StorageEventParser.ParseItemDelta(whole);
            Assert.NotNull(delta);
            Assert.Equal(12, delta!.Value.Quantity);

            var harvest = new Dictionary<byte, object>
            {
                [4] = "T4_WOOD", [5] = 1.5d, [9] = "zone"
            };
            var record = GatheringEventParser.ParseHarvest(harvest, "Alice", "s1", DateTimeOffset.UtcNow);
            Assert.NotNull(record);
            Assert.Equal(1, record!.Quantity); // rejected quantity falls back to one
        });
    }

    [Fact]
    public void LootParserDoesNotReadCommaDecimalsAsThousands()
    {
        InCommaDecimalCulture(() =>
        {
            var fraction = new Dictionary<byte, object> { [2] = "Thief", [4] = "T4_WOOD", [5] = 1.5d };
            var loot = LootEventParser.Parse(fraction, "Alice", "s1", DateTimeOffset.UtcNow);
            Assert.NotNull(loot);
            Assert.Equal(1, loot!.Quantity);

            var whole = new Dictionary<byte, object> { [2] = "Thief", [4] = "T4_WOOD", [5] = 7L };
            Assert.Equal(7, LootEventParser.Parse(whole, "Alice", "s1", DateTimeOffset.UtcNow)!.Quantity);
        });
    }

    // 14: the mail-type cache is replaced per fetch and capped, but recent mails still resolve.

    [Fact]
    public void MailTypeCacheIsBoundedAndKeepsRecentMails()
    {
        var bus = new RecordingBus();
        var receiver = new CaptureReceiver(bus, () => "Alice")
        {
            MailInfosOperationCode = 50,
            MailReadOperationCode = 51
        };

        const int count = 600;
        var ids = Enumerable.Range(0, count).Select(index => (long)index).ToArray();
        var subjects = Enumerable.Range(0, count).Select(index => $"mail-{index}").ToArray();
        var types = Enumerable.Range(0, count)
            .Select(index => index == 0 ? "sale" : index == count - 1 ? "purchase" : "mail").ToArray();
        var stamps = Enumerable.Range(0, count).Select(index => 1_700_000_000_000L + index).ToArray();
        Respond(receiver, 50, new Dictionary<byte, object>
        {
            [3] = ids, [7] = subjects, [11] = types, [12] = stamps
        });

        var cacheField = typeof(CaptureReceiver).GetField("_mailTypes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cache = (Dictionary<string, string>)cacheField.GetValue(receiver)!;
        Assert.True(cache.Count <= 512, $"cache grew to {cache.Count} entries");
        Assert.False(cache.ContainsKey("0"));
        Assert.True(cache.ContainsKey("599"));

        Assert.Equal("mail", ReadTrade(receiver, bus, "0").Kind);          // evicted: type is unknown again
        Assert.Equal("purchase", ReadTrade(receiver, bus, "599").Kind);    // recent: type still resolves
    }

    private static TradeEvent ReadTrade(CaptureReceiver receiver, RecordingBus bus, string mailId)
    {
        Respond(receiver, 51, new Dictionary<byte, object>
        {
            [0] = mailId, [1] = "1|T4_WOOD|100|100"
        });
        return bus.Published.OfType<TradeEvent>().Last();
    }

    private static void Respond(CaptureReceiver receiver, byte code, Dictionary<byte, object> parameters) =>
        OnResponseMethod.Invoke(receiver, new object[] { code, (short)0, "", parameters });

    // 15: Version is the single source for assembly and file versions.

    [Fact]
    public void VersionIsTheOnlyVersionSource()
    {
        var props = File.ReadAllText(Path.Combine(RepoRoot, "Directory.Build.props"));
        Assert.DoesNotContain("<AssemblyVersion>", props);
        Assert.DoesNotContain("<FileVersion>", props);

        var version = Regex.Match(props, @"<Version>\s*([^<\s]+)\s*</Version>").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(version));

        var assembly = typeof(CaptureLog).Assembly;
        var fileVersion = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version;
        var productVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.StartsWith(version, fileVersion);   // SDK derives FileVersion from Version
        Assert.Equal(version, productVersion);     // ProductVersion is the same Version
    }

    // 16: a deliberate test-time failure must not append to the user's real log file.

    [Fact]
    public void CaptureLogSkipsTheFileSinkUnderTestHost()
    {
        var marker = $"wave4-{Guid.NewGuid():N}";
        Assert.DoesNotContain(marker, ExistingLogContents());

        CaptureLog.WriteWarn(typeof(Wave4ParsingTests), marker);
        Assert.DoesNotContain(marker, ExistingLogContents());

        CaptureLog.WriteError(typeof(Wave4ParsingTests), new InvalidOperationException(marker));
        Assert.Contains(marker, CaptureLog.LastError ?? "");
        Assert.DoesNotContain(marker, ExistingLogContents());
    }

    private static string ExistingLogContents()
    {
        var contents = new StringBuilder();
        try
        {
            if (!Directory.Exists(CaptureLog.LogDirectory)) return "";
            foreach (var path in Directory.EnumerateFiles(CaptureLog.LogDirectory, "*.log"))
            {
                try
                {
                    contents.AppendLine(File.ReadAllText(path));
                }
                catch (IOException)
                {
                    // A locked log file cannot hide the marker written by another file.
                }
            }
        }
        catch (IOException)
        {
            // Diagnostics are best-effort here too.
        }
        return contents.ToString();
    }

    private sealed class RecordingBus : IEventBus
    {
        public List<object> Published { get; } = [];

        public void Subscribe<T>(Action<T> handler) { }

        public void Subscribe<T>(Func<T, Task> handler) { }

        public Task PublishAsync<T>(T domainEvent, CancellationToken cancellationToken = default)
        {
            Published.Add(domainEvent!);
            return Task.CompletedTask;
        }
    }
}
