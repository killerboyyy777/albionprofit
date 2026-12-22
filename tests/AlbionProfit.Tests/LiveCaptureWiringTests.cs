// Wiring checks for the real Npcap backend registration, honest provider selection,
// specific backend failure states in Settings, and distinct op-code diagnostics.
// No live Npcap, raw socket, network or Albion process is used.
using AlbionProfit.App.Capture;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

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
    public void DistinctOpCodesAreLoggedOnceWithKeysAndRunningCounter()
    {
        var lines = new List<string>();
        CaptureLog.DiagnosticObserver = lines.Add;
        try
        {
            CaptureLog.ResetOpCodeDiagnostics();
            CaptureLog.LogOperationRequest(17, new Dictionary<byte, object> { [3] = 2, [1] = 1 });
            CaptureLog.LogOperationRequest(17, new Dictionary<byte, object> { [1] = 1, [9] = 3 });
            CaptureLog.LogOperationResponse(66, 0, null, new Dictionary<byte, object> { [7] = 7, [0] = "T4_CLOTH" });
            CaptureLog.LogEvent(29, new Dictionary<byte, object> { [8] = "Guild", [1] = "Bob", [7] = "id" });

            Assert.Equal(3, lines.Count);
            Assert.Contains("[DEBUG] REQUEST code=17 keys=[1,3] count=1 (distinct=1)", lines[0]);
            Assert.Contains("[DEBUG] RESPONSE code=66 keys=[0,7] return=0 count=1 (distinct=2)", lines[1]);
            Assert.Contains("[DEBUG] EVENT code=29 keys=[1,7,8] count=1 (distinct=3)", lines[2]);
        }
        finally
        {
            CaptureLog.DiagnosticObserver = null;
            CaptureLog.ResetOpCodeDiagnostics();
        }
    }

    [Fact]
    public void OpCodeDiagnosticsResetOnSessionBoundary()
    {
        var lines = new List<string>();
        CaptureLog.DiagnosticObserver = lines.Add;
        try
        {
            CaptureLog.ResetOpCodeDiagnostics();
            CaptureLog.LogOperationRequest(17, new Dictionary<byte, object> { [1] = 1 });
            CaptureLog.ResetOpCodeDiagnostics();
            CaptureLog.LogOperationRequest(17, new Dictionary<byte, object> { [1] = 1, [4] = 4 });

            Assert.Equal(2, lines.Count);
            Assert.Contains("keys=[1] count=1 (distinct=1)", lines[0]);
            Assert.Contains("keys=[1,4] count=1 (distinct=1)", lines[1]);
        }
        finally
        {
            CaptureLog.DiagnosticObserver = null;
            CaptureLog.ResetOpCodeDiagnostics();
        }

        // Reset is wired to both capture start and the single authoritative character switch.
        Assert.Contains("CaptureLog.ResetOpCodeDiagnostics()", Source("Capture", "CaptureHost.cs"));
        var services = Source("Services", "AppServices.cs");
        var handler = services[(services.IndexOf("CaptureReceiver.CharacterChanged +=", StringComparison.Ordinal)..)];
        Assert.Contains("CaptureLog.ResetOpCodeDiagnostics()", handler[..400]);
        Assert.Contains("Sessions.DetectedChangeAsync(e.CharacterName)", handler[..400]);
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
