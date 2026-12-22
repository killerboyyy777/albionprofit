// Wiring checks for the real Npcap backend registration, honest provider selection,
// specific backend failure states in Settings, and distinct op-code diagnostics.
// No live Npcap, raw socket, network or Albion process is used.
using System.Reflection;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

[Collection("StaticAppServices")]
public sealed class LiveCaptureWiringTests
{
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

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    [Fact]
    public void NpcapIsRegisteredAndSocketsFailsHonestly()
    {
        using var bus = new EventBus();
        using var host = new CaptureHost(bus, new CaptureReceiver(bus));
        var backend = new StubCaptureBackend(CaptureStartResult.Ok(1));
        AppServices.RegisterCaptureProviders(host, _ => { }, () => backend);

        host.SelectedProvider = CaptureProviderKind.Npcap;
        var started = host.Start();
        Assert.True(started.Success);
        Assert.True(host.IsRunning);
        Assert.Equal(1, backend.StartCalls);
        Assert.Null(host.LastFailure);

        host.SelectedProvider = CaptureProviderKind.Sockets;
        var failed = host.Start();
        Assert.False(failed.Success);
        Assert.False(host.IsRunning);
        Assert.Contains("not implemented", failed.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Npcap", failed.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(failed.Message, host.LastFailure);
        Assert.True(backend.StopCalls >= 1);

        // The real startup path registers the actual Npcap backend, not a stub.
        var services = Source("Services", "AppServices.cs");
        Assert.Contains("RegisterCaptureProviders(Capture, payload => CaptureReceiver.ReceivePacket(payload))", services);
        Assert.Contains("new NpcapCaptureBackend()", services);
    }

    [Fact]
    public void CaptureHostStartReportsFactoryFailureInsteadOfThrowing()
    {
        using var bus = new EventBus();
        using var host = new CaptureHost(bus, new CaptureReceiver(bus));
        var statuses = new List<CaptureStatusEvent>();
        host.StatusChanged += (_, status) => statuses.Add(status);
        host.RegisterProvider(CaptureProviderKind.Npcap,
            () => throw new InvalidOperationException("Npcap driver access denied"));

        var result = host.Start();
        Assert.False(result.Success);
        Assert.False(host.IsRunning);
        Assert.Contains("Npcap driver access denied", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Npcap driver access denied", host.LastFailure ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains(statuses, status => !status.IsRunning);

        var auto = new CaptureAutoStart(host);
        Assert.False(auto.TryStart(true));
        Assert.Contains("Capture unavailable", auto.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Npcap driver access denied", auto.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DistinctOpCodesAreLoggedOnceWithShapesAndRunningCounter()
    {
        var lines = new List<string>();
        var previous = CaptureLog.DiagnosticObserver;
        CaptureLog.DiagnosticObserver = lines.Add;
        try
        {
            CaptureLog.ResetOpCodeDiagnostics();
            CaptureLog.LogOperationRequest(17, new Dictionary<byte, object> { [3] = 2, [1] = 1 });
            // A repeat with different keys/values must not emit another line, but must
            // advance the running counter for this (kind, code).
            CaptureLog.LogOperationRequest(17, new Dictionary<byte, object> { [1] = 1, [9] = 3 });
            CaptureLog.LogOperationResponse(66, 0, null, new Dictionary<byte, object> { [7] = 7, [0] = "T4_CLOTH" });
            CaptureLog.LogEvent(29, new Dictionary<byte, object> { [8] = "Guild", [1] = "Bob", [7] = "id" });

            var debugLines = lines.Where(line => line.Contains("[DEBUG]", StringComparison.Ordinal)).ToList();
            Assert.Equal(3, debugLines.Count);
            Assert.Contains("[DEBUG] REQUEST code=17 shapes=[1:int,3:int] count=1 (distinct=1)", debugLines[0]);
            Assert.Contains("[DEBUG] RESPONSE code=66 shapes=[0:string(8),7:int] return=0 count=1 (distinct=2)", debugLines[1]);
            Assert.Contains("[DEBUG] EVENT code=29 shapes=[1:string(3),7:string(2),8:string(5)] count=1 (distinct=3)", debugLines[2]);
            Assert.DoesNotContain("T4_CLOTH", string.Join("\n", debugLines));
            Assert.DoesNotContain("Guild", string.Join("\n", debugLines));
            Assert.DoesNotContain("Bob", string.Join("\n", debugLines));

            var request = OpCodeRecord("REQUEST", 17);
            Assert.Equal(2, request.Count);
            Assert.Equal("[1:int,3:int]", request.Shapes);
            Assert.Equal(1, OpCodeRecord("RESPONSE", 66).Count);
            Assert.Equal(1, OpCodeRecord("EVENT", 29).Count);
        }
        finally
        {
            CaptureLog.DiagnosticObserver = previous;
            CaptureLog.ResetOpCodeDiagnostics();
        }
    }

    [Fact]
    public void OpCodeShapesRecordTypesAndLengthsNeverContent()
    {
        // RESPONSE code 1 carries a character-name-shaped string at key 2;
        // the diagnostic must reveal which key and its length, not the name.
        const string characterName = "SunBringer42"; // 12 characters
        var lines = new List<string>();
        var previous = CaptureLog.DiagnosticObserver;
        CaptureLog.DiagnosticObserver = lines.Add;
        try
        {
            CaptureLog.ResetOpCodeDiagnostics();
            CaptureLog.LogOperationResponse(1, 0, null, new Dictionary<byte, object>
            {
                [0] = 7,
                [1] = new byte[] { 9, 8, 7 },
                [2] = characterName,
                [3] = true,
                [4] = null!,
                [5] = new Dictionary<byte, object> { [1] = "secret-dict-value" },
                [6] = new object[] { "secret-array-value" },
                [7] = 2.5f,
                [8] = 3.5d,
                [9] = 1.25m,
                [10] = (byte)4,
                [11] = new object(),
            });

            var debugLines = lines.Where(line => line.Contains("[DEBUG]", StringComparison.Ordinal)).ToList();
            Assert.Single(debugLines);
            Assert.Contains(
                "[DEBUG] RESPONSE code=1 shapes=[0:int,1:bytes(3),2:string(12),3:bool,4:null,"
                + "5:dict(1),6:array(1),7:float,8:double,9:decimal,10:byte,11:obj]"
                + " return=0 count=1 (distinct=1)",
                debugLines[0]);
            AssertNoParameterContent(debugLines[0], characterName);
            Assert.DoesNotContain("secret-dict-value", debugLines[0]);
            Assert.DoesNotContain("secret-array-value", debugLines[0]);
            Assert.Equal("[0:int,1:bytes(3),2:string(12),3:bool,4:null,5:dict(1),6:array(1),7:float,8:double,9:decimal,10:byte,11:obj]",
                OpCodeRecord("RESPONSE", 1).Shapes);

            // A second call with a different name still logs once and only increments the counter.
            CaptureLog.LogOperationResponse(1, 0, null, new Dictionary<byte, object>
            {
                [2] = "AnotherHiddenName",
            });
            var allDebug = lines.Where(line => line.Contains("[DEBUG]", StringComparison.Ordinal)).ToList();
            Assert.Single(allDebug);
            Assert.Equal(allDebug[0], debugLines[0]);
            AssertNoParameterContent(allDebug[0], "AnotherHiddenName");
            var record = OpCodeRecord("RESPONSE", 1);
            Assert.Equal(2, record.Count);
            Assert.Equal("[0:int,1:bytes(3),2:string(12),3:bool,4:null,5:dict(1),6:array(1),7:float,8:double,9:decimal,10:byte,11:obj]",
                record.Shapes);
        }
        finally
        {
            CaptureLog.DiagnosticObserver = previous;
            CaptureLog.ResetOpCodeDiagnostics();
        }
    }

    [Fact]
    public void OpCodeDiagnosticsResetOnSessionBoundary()
    {
        var lines = new List<string>();
        var previous = CaptureLog.DiagnosticObserver;
        CaptureLog.DiagnosticObserver = lines.Add;
        try
        {
            CaptureLog.ResetOpCodeDiagnostics();
            CaptureLog.LogOperationRequest(17, new Dictionary<byte, object> { [1] = 1 });
            CaptureLog.ResetOpCodeDiagnostics();
            CaptureLog.LogOperationRequest(17, new Dictionary<byte, object> { [1] = 1, [4] = 4 });

            var debugLines = lines.Where(line => line.Contains("[DEBUG]", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, debugLines.Count);
            Assert.Contains("shapes=[1:int] count=1 (distinct=1)", debugLines[0]);
            Assert.Contains("shapes=[1:int,4:int] count=1 (distinct=1)", debugLines[1]);
            Assert.Equal(1, OpCodeRecord("REQUEST", 17).Count);
        }
        finally
        {
            CaptureLog.DiagnosticObserver = previous;
            CaptureLog.ResetOpCodeDiagnostics();
        }

        // Reset is wired to both capture start and the single authoritative character switch.
        Assert.Contains("CaptureLog.ResetOpCodeDiagnostics()", Source("Capture", "CaptureHost.cs"));
        var services = Source("Services", "AppServices.cs");
        var handler = services[(services.IndexOf("CaptureReceiver.CharacterChanged +=", StringComparison.Ordinal)..)];
        Assert.Contains("CaptureLog.ResetOpCodeDiagnostics()", handler[..400]);
        Assert.Contains("Sessions.DetectedChangeAsync(e.CharacterName)", handler[..400]);
    }

    private static (int Count, string Shapes) OpCodeRecord(string kind, byte code)
    {
        var map = (System.Collections.IDictionary)typeof(CaptureLog)
            .GetField("DistinctOpCodes", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var entry = (ValueTuple<int, string>)map[(kind, code)]!;
        return (entry.Item1, entry.Item2);
    }

    private static void AssertNoParameterContent(string line, string value)
    {
        Assert.DoesNotContain(value, line);
        // Check long substrings too: no part of a character name may reach the log.
        for (var start = 0; start <= value.Length - 6; start++)
        {
            for (var length = 6; length <= value.Length - start; length++)
            {
                Assert.DoesNotContain(value.Substring(start, length), line);
            }
        }
    }

    [Fact]
    public void SettingsSurfacesSpecificBackendFailureStates()
    {
        var missing = NpcapDetector.Describe(_ => null);
        Assert.Contains("not detected", missing, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("automatic", missing, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(NpcapDetector.OfficialPage, missing);

        var gameNotRunning = SettingsViewModel.DescribeBackendStatus(missing,
            CaptureProviderKind.Npcap, "Albion Online is not running.");
        Assert.Contains("Albion Online is not running.", gameNotRunning);
        Assert.Contains("elevated", gameNotRunning, StringComparison.OrdinalIgnoreCase);

        var denied = SettingsViewModel.DescribeBackendStatus(NpcapDetector.Describe(_ => "Npcap 1.90"),
            CaptureProviderKind.Npcap, "Npcap driver access denied; allow non-admin users or run elevated.");
        Assert.Contains("denied", denied, StringComparison.OrdinalIgnoreCase);

        var elevated = SettingsViewModel.DescribeBackendStatus(NpcapDetector.Describe(_ => "Npcap 1.90"),
            CaptureProviderKind.Npcap, "Albion Online is running elevated; capture needs elevation too.");
        Assert.Contains("running elevated", elevated, StringComparison.OrdinalIgnoreCase);

        var noTraffic = SettingsViewModel.DescribeBackendStatus(NpcapDetector.Describe(_ => "Npcap 1.90"),
            CaptureProviderKind.Npcap, null, isRunning: true, gameDataDetected: false);
        Assert.Contains("no Albion Online traffic", noTraffic, StringComparison.OrdinalIgnoreCase);

        var sockets = SettingsViewModel.DescribeBackendStatus(missing,
            CaptureProviderKind.Sockets, null);
        Assert.Contains("Raw-socket capture is not implemented yet; choose Npcap.", sockets);
    }

    [Fact]
    public void SettingsViewModelExposesBothProvidersAndLiveFailureDiagnostic()
    {
        var vm = new SettingsViewModel(() => (0, 0), startTimer: false,
            backendDiagnostic: () => "Albion Online is not running.");
        Assert.Equal(2, vm.Providers.Length);
        Assert.Contains(CaptureProviderKind.Npcap, vm.Providers);
        Assert.Contains(CaptureProviderKind.Sockets, vm.Providers);
        Assert.Equal("Albion Online is not running.", vm.CaptureStatus);
        Assert.Contains("Albion Online is not running.", vm.BackendStatus);
        // Deterministic check of the missing-Npcap description (independent of this machine's registry).
        Assert.Contains("automatic", NpcapDetector.Describe(_ => null), StringComparison.OrdinalIgnoreCase);
        Assert.True(NpcapDetector.IsInstalled(path =>
            path.EndsWith("NpcapInst", StringComparison.OrdinalIgnoreCase) ? "Npcap" : null));

        vm.Provider = CaptureProviderKind.Sockets;
        Assert.Contains("Raw-socket capture is not implemented yet; choose Npcap.", vm.BackendStatus);

        var view = Source("Views", "SettingsView.xaml");
        Assert.Contains("Text=\"{Binding BackendStatus}\"", view);
        Assert.Contains("Text=\"{Binding CaptureStatus}\"", view);
        Assert.Contains("ItemsSource=\"{Binding Providers}\"", view);
        Assert.Contains("Tag=\"Packet source\"", view);
        Assert.Contains("Tag=\"Start capture\"", view);
        Assert.Contains("Tag=\"Stop\"", view);
    }

    private sealed class StubCaptureBackend(CaptureStartResult result) : ICaptureBackend
    {
        public int StartCalls { get; private set; }

        public int StopCalls { get; private set; }

        public CaptureStartResult Start(Action<byte[]> onPayload)
        {
            StartCalls++;
            return result;
        }

        public void Stop() => StopCalls++;

        public void Dispose() { }
    }
}
