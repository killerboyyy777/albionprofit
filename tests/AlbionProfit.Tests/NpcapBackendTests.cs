using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Services;
using PacketDotNet;
using SharpPcap;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Headless coverage for the real Npcap backend: failure states, injectable probes,
/// BPF filter generation and UDP/Photon frame filtering. No Npcap or live network needed.
/// </summary>
public sealed class NpcapBackendTests
{
    private const ushort GamePort = 5050;

    [Fact]
    public void GameNotRunning_ReturnsFailedWithClearMessage()
    {
        var probes = HappyProbes();
        probes.GetGameProcesses = () => [];

        using var backend = new NpcapCaptureBackend(probes);
        CaptureStartResult? result = null;
        var logs = CaptureDiagnostics(() => result = backend.Start(_ => { }));

        Assert.False(result!.Success);
        Assert.Equal(0, result!.SourceCount);
        Assert.Equal(NpcapCaptureBackend.GameNotRunningMessage, result!.Message);
        Assert.Contains("manual mode", result!.Message);
        Assert.Contains(logs, line => line.Contains("[WARN]") && line.Contains("manual mode"));
    }

    [Fact]
    public void NpcapNotInstalled_ReturnsFailedWithOfficialDownloadMessage()
    {
        var probes = HappyProbes();
        probes.IsNpcapInstalled = () => false;

        using var backend = new NpcapCaptureBackend(probes);
        var result = backend.Start(_ => { });

        Assert.False(result.Success);
        Assert.Contains("Npcap is not installed or could not be opened", result.Message);
        Assert.Contains(NpcapDetector.OfficialPage, result.Message);
    }

    [Fact]
    public void WpcapDllAbsent_ReturnsFailed()
    {
        var probes = HappyProbes();
        probes.IsWpcapAvailable = () => false;

        using var backend = new NpcapCaptureBackend(probes);
        var result = backend.Start(_ => { });

        Assert.False(result.Success);
        Assert.Contains("Npcap is not installed or could not be opened", result.Message);
    }

    [Fact]
    public void DeviceOpenDenied_ReturnsFailedAndLogsError()
    {
        var sink = new TestErrorSink();
        var previous = CaptureLog.ErrorSink;
        CaptureLog.ErrorSink = sink;
        try
        {
            var device = new FakeNpcapDevice { OpenException = new UnauthorizedAccessException("access denied") };
            using var backend = new NpcapCaptureBackend(HappyProbes(device));
            CaptureStartResult? result = null;
            var logs = CaptureDiagnostics(() => result = backend.Start(_ => { }));

            Assert.False(result!.Success);
            Assert.Contains("Npcap is not installed or could not be opened", result!.Message);
            Assert.Contains("UnauthorizedAccessException", sink.LastError ?? "");
            Assert.Contains(logs, line => line.Contains("[ERROR]") && line.Contains("UnauthorizedAccessException"));
            Assert.Equal(1, device.OpenCount);
        }
        finally
        {
            CaptureLog.ErrorSink = previous;
        }
    }

    [Fact]
    public void NoNpcapDevices_ReturnsFailed()
    {
        using var backend = new NpcapCaptureBackend(HappyProbes());
        var result = backend.Start(_ => { });

        Assert.False(result.Success);
        Assert.Contains("Npcap is not installed or could not be opened", result.Message);
    }

    [Fact]
    public void ElevatedGameWithUnelevatedApp_ReturnsFailedWithElevationMessage()
    {
        var probes = HappyProbes();
        probes.GetGameProcesses = () => [new NpcapGameProcess(4242, "Albion-Online", IsElevated: true)];
        probes.IsCurrentProcessElevated = () => false;

        using var backend = new NpcapCaptureBackend(probes);
        CaptureStartResult? result = null;
        var logs = CaptureDiagnostics(() => result = backend.Start(_ => { }));

        Assert.False(result!.Success);
        Assert.Contains("elevated", result!.Message);
        Assert.Contains("Npcap", result!.Message);
        Assert.Contains(logs, line => line.Contains("[WARN]") && line.Contains("elevated"));
    }

    [Fact]
    public void ElevatedGameWithElevatedApp_IsAllowed()
    {
        var device = new FakeNpcapDevice();
        var probes = HappyProbes(device);
        probes.GetGameProcesses = () => [new NpcapGameProcess(4242, "Albion-Online", IsElevated: true)];
        probes.IsCurrentProcessElevated = () => true;

        using var backend = new NpcapCaptureBackend(probes);
        var result = backend.Start(_ => { });

        Assert.True(result.Success);
        Assert.Equal(1, result.SourceCount);
        backend.Stop();
    }

    [Fact]
    public void NoActiveUdpEndpoints_ReturnsFailed()
    {
        var probes = HappyProbes();
        probes.GetUdpPortsForPids = _ => new HashSet<ushort>();

        using var backend = new NpcapCaptureBackend(probes);
        var result = backend.Start(_ => { });

        Assert.False(result.Success);
        Assert.Contains("UDP endpoints", result.Message);
    }

    [Theory]
    [InlineData(new ushort[] { 5050, 5052, 5050 }, "udp and (port 5050 or port 5052)")]
    [InlineData(new ushort[] { 5050 }, "udp and (port 5050)")]
    [InlineData(new ushort[] { }, "")]
    public void BuildUdpFilter_IsSilentPortOnlyBpf(ushort[] ports, string expected)
    {
        Assert.Equal(expected, NpcapCaptureBackend.BuildUdpFilter(ports));
    }

    [Fact]
    public void Start_SetsSilentConfigurationAndPortFilterBeforeCapture()
    {
        var device = new FakeNpcapDevice();
        var probes = HappyProbes(device);
        probes.GetActiveUdpPorts = () => new HashSet<ushort> { 5050, 5052 };
        probes.GetUdpPortsForPids = _ => new HashSet<ushort> { 5052, 5050 };
        probes.NoTrafficTimeout = TimeSpan.FromSeconds(30);

        using var backend = new NpcapCaptureBackend(probes);
        var result = backend.Start(_ => { });

        Assert.True(result.Success);
        Assert.Equal("udp and (port 5050 or port 5052)", device.Filter);
        Assert.True(device.FilterWasSetBeforeStart);
        Assert.NotNull(device.Configuration);
        Assert.Equal(DeviceModes.Promiscuous, device.Configuration!.Mode);
        Assert.Equal(1000, device.Configuration.ReadTimeout);
        Assert.Equal(65535, device.Configuration.Snaplen);
        Assert.Null(device.Configuration.Credentials);
        Assert.Null(device.Configuration.Monitor);
        Assert.Null(device.Configuration.MinToCopy);
        Assert.Equal(1, device.StartCount);
        backend.Stop();
        Assert.Equal(1, device.StopCount);
        Assert.Equal(1, device.DisposeCount);
    }

    [Fact]
    public void TryExtractPhotonPayload_ForwardsMatchingUdpPhotonPrefix()
    {
        var photon = PhotonLike();
        var frame = BuildUdpFrame(5050, 12345, photon);
        var ports = new HashSet<ushort> { GamePort };

        var payload = NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, frame, ports);

        Assert.NotNull(payload);
        Assert.Equal(photon, payload);
    }

    [Fact]
    public void TryExtractPhotonPayload_AcceptsSourceOrDestinationPortAndIpv6()
    {
        var photon = PhotonLike();
        var ports = new HashSet<ushort> { GamePort };

        var outbound = BuildUdpFrame(GamePort, 12345, photon);
        var inbound = BuildUdpFrame(12345, GamePort, photon);
        var ipv6 = BuildUdpFrame(GamePort, 12345, photon, ipv6: true);

        Assert.Equal(photon, NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, outbound, ports));
        Assert.Equal(photon, NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, inbound, ports));
        Assert.Equal(photon, NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, ipv6, ports));
    }

    [Fact]
    public void TryExtractPhotonPayload_IgnoresNonUdpMismatchedPortAndTruncated()
    {
        var photon = PhotonLike();
        var ports = new HashSet<ushort> { GamePort };

        var tcp = BuildTcpFrame(GamePort, 12345, photon);
        var wrongPort = BuildUdpFrame(9999, 12345, photon);
        var shortPayload = BuildUdpFrame(GamePort, 12345, photon[..8]);
        var badCommandLength = PhotonLike(commandCount: 1);
        BinaryPrimitives.WriteInt32BigEndian(badCommandLength.AsSpan(16, 4), 0x7FFFFFFF);
        var truncatedPhoton = BuildUdpFrame(GamePort, 12345, badCommandLength);

        Assert.Null(NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, tcp, ports));
        Assert.Null(NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, wrongPort, ports));
        Assert.Null(NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, shortPayload, ports));
        Assert.Null(NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, truncatedPhoton, ports));
        Assert.Null(NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, [], ports));
        Assert.Null(NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, [0xFF, 0xFF, 0xFF], ports));
        Assert.Null(NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, photon, ports));
        Assert.Null(NpcapCaptureBackend.TryExtractPhotonPayload(LinkLayers.Ethernet, BuildUdpFrame(GamePort, 12345, photon), new HashSet<ushort>()));
    }

    [Fact]
    public void EmittedFrames_OnlyMatchingPhotonPayloadsReachOnPayload()
    {
        var device = new FakeNpcapDevice();
        using var backend = new NpcapCaptureBackend(HappyProbes(device));
        var received = new List<byte[]>();
        var result = backend.Start(payload => received.Add(payload));
        Assert.True(result.Success);

        var photon = PhotonLike();
        device.Emit(BuildUdpFrame(GamePort, 12345, photon));
        device.Emit(BuildUdpFrame(9999, 12345, photon));
        device.Emit(BuildTcpFrame(GamePort, 12345, photon));
        device.Emit(BuildUdpFrame(GamePort, 12345, photon[..8]));
        device.Emit(BuildUdpFrame(GamePort, 12345, photon));

        Assert.Equal(2, received.Count);
        Assert.All(received, payload => Assert.Equal(photon, payload));
        backend.Stop();
        backend.Dispose();
        backend.Dispose();
        Assert.Equal(1, device.StopCount);
        Assert.Equal(1, device.DisposeCount);
        device.Emit(BuildUdpFrame(GamePort, 12345, photon));
        Assert.Equal(2, received.Count);
    }

    [Fact]
    public async Task NoTrafficWatchdog_WarnsOnceAndDoesNotCrash()
    {
        var device = new FakeNpcapDevice();
        var probes = HappyProbes(device);
        probes.NoTrafficTimeout = TimeSpan.FromMilliseconds(30);
        probes.WaitForNoTraffic = (delay, token) => Task.Delay(delay, token);

        using var backend = new NpcapCaptureBackend(probes);
        var warned = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var warnings = 0;
        backend.NoTrafficWarning += (_, message) =>
        {
            Interlocked.Increment(ref warnings);
            warned.TrySetResult(message);
        };

        var lines = new List<string>();
        var previous = CaptureLog.DiagnosticObserver;
        CaptureLog.DiagnosticObserver = line => lines.Add(line);
        string message;
        try
        {
            var result = backend.Start(_ => { });
            Assert.True(result.Success);
            message = await warned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            CaptureLog.DiagnosticObserver = previous;
        }
        Assert.Contains(NpcapCaptureBackend.NoTrafficMessagePrefix, message);
        Assert.Contains(lines, line => line.Contains("[WARN]") && line.Contains(NpcapCaptureBackend.NoTrafficMessagePrefix));

        // Traffic arriving after the warning suppresses any further warning.
        device.Emit(BuildUdpFrame(GamePort, 12345, PhotonLike()));
        await Task.Delay(80);
        Assert.Equal(1, warnings);
        backend.Stop();
    }

    [Fact]
    public async Task Stop_CancelsNoTrafficWatchdog()
    {
        var device = new FakeNpcapDevice();
        var probes = HappyProbes(device);
        probes.NoTrafficTimeout = TimeSpan.FromMilliseconds(80);
        probes.WaitForNoTraffic = (delay, token) => Task.Delay(delay, token);

        var backend = new NpcapCaptureBackend(probes);
        var warnings = 0;
        backend.NoTrafficWarning += (_, _) => Interlocked.Increment(ref warnings);
        Assert.True(backend.Start(_ => { }).Success);
        backend.Stop();
        await Task.Delay(150);
        Assert.Equal(0, warnings);
        backend.Dispose();
    }

    private static List<string> CaptureDiagnostics(Action action)
    {
        var lines = new List<string>();
        var previous = CaptureLog.DiagnosticObserver;
        CaptureLog.DiagnosticObserver = line => lines.Add(line);
        try { action(); }
        finally { CaptureLog.DiagnosticObserver = previous; }
        return lines;
    }

    private static NpcapBackendProbes HappyProbes(params FakeNpcapDevice[] devices) => new()
    {
        GetGameProcesses = () => [new NpcapGameProcess(4242, "Albion-Online", IsElevated: false)],
        GetActiveUdpPorts = () => new HashSet<ushort> { GamePort },
        GetUdpPortsForPids = _ => new HashSet<ushort> { GamePort },
        IsNpcapInstalled = () => true,
        IsWpcapAvailable = () => true,
        IsProcessElevated = _ => false,
        IsCurrentProcessElevated = () => false,
        NoTrafficTimeout = TimeSpan.FromSeconds(30),
        EnumerateDevices = () => devices
    };

    private static byte[] PhotonLike(int commandCount = 0)
    {
        var bytes = new byte[12 + commandCount * 12];
        bytes[0] = 0xF3;
        bytes[2] = 0; // not encrypted
        bytes[3] = (byte)commandCount;
        return bytes;
    }

    private static byte[] BuildUdpFrame(ushort sourcePort, ushort destinationPort, byte[] payload,
        bool ipv6 = false)
    {
        var udp = new UdpPacket(sourcePort, destinationPort) { PayloadData = payload };
        if (ipv6)
        {
            var ip = new IPv6Packet(IPAddress.Parse("fe80::1"), IPAddress.Parse("fe80::2"))
            {
                Protocol = ProtocolType.Udp,
                PayloadPacket = udp
            };
            return new EthernetPacket(
                PhysicalAddress.Parse("001122334455"),
                PhysicalAddress.Parse("AABBCCDDEEFF"),
                EthernetType.IPv6) { PayloadPacket = ip }.Bytes;
        }
        var ipv4 = new IPv4Packet(IPAddress.Parse("192.168.1.20"), IPAddress.Parse("192.168.1.1"))
        {
            Protocol = ProtocolType.Udp,
            PayloadPacket = udp
        };
        return new EthernetPacket(
            PhysicalAddress.Parse("001122334455"),
            PhysicalAddress.Parse("AABBCCDDEEFF"),
            EthernetType.IPv4) { PayloadPacket = ipv4 }.Bytes;
    }

    private static byte[] BuildTcpFrame(ushort sourcePort, ushort destinationPort, byte[] payload)
    {
        var tcp = new TcpPacket(sourcePort, destinationPort) { PayloadData = payload };
        var ipv4 = new IPv4Packet(IPAddress.Parse("192.168.1.20"), IPAddress.Parse("192.168.1.1"))
        {
            Protocol = ProtocolType.Tcp,
            PayloadPacket = tcp
        };
        return new EthernetPacket(
            PhysicalAddress.Parse("001122334455"),
            PhysicalAddress.Parse("AABBCCDDEEFF"),
            EthernetType.IPv4) { PayloadPacket = ipv4 }.Bytes;
    }

    private sealed class TestErrorSink : ICaptureErrorSink
    {
        public string? LastError { get; private set; }

        public void SetLastError(string? message) => LastError = message;
    }

    private sealed class FakeNpcapDevice : INpcapDevice
    {
        public string Name => "Fake Npcap device";
        public LinkLayers LinkType { get; set; } = LinkLayers.Ethernet;
        public DeviceConfiguration? Configuration { get; private set; }
        public string? Filter { get; set; }
        public Exception? OpenException { get; set; }
        public bool FilterWasSetBeforeStart { get; private set; }
        public int OpenCount { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int DisposeCount { get; private set; }

        private Action<byte[]>? _handler;

        public void Open(DeviceConfiguration configuration)
        {
            OpenCount++;
            Configuration = configuration;
            if (OpenException is not null) throw OpenException;
        }

        public void StartCapture(Action<byte[]> onFrame)
        {
            StartCount++;
            FilterWasSetBeforeStart = Filter is not null;
            _handler = onFrame;
        }

        public void StopCapture() => StopCount++;

        public void Dispose() => DisposeCount++;

        public void Emit(byte[] frame) => _handler?.Invoke(frame);
    }
}
