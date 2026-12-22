// Npcap capture backend built on SharpPcap 6.3.0 (MIT) and PacketDotNet 1.4.8 (MIT).
// Uses Windows iphlpapi/advapi32 P/Invoke to bind UDP endpoints to the Albion process
// and to detect an elevated game. No reassembly: Photon datagrams arrive whole and
// PhotonParser owns all fragment, timeout and size bounds.
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using AlbionProfit.App.Capture.PhotonPackageParser;
using AlbionProfit.App.Services;
using PacketDotNet;
using SharpPcap;
using SharpPcap.LibPcap;

namespace AlbionProfit.App.Capture;

/// <summary>Minimal description of a running Albion process, independent of OS handles.</summary>
public sealed record NpcapGameProcess(int Id, string ProcessName, bool IsElevated);

/// <summary>
/// Injectable probes for <see cref="NpcapCaptureBackend"/>. Defaults query the live
/// Windows machine; tests replace individual delegates to simulate every failure state
/// without Npcap or the game.
/// </summary>
public sealed class NpcapBackendProbes
{
    public static NpcapBackendProbes Default { get; } = new();

    public NpcapBackendProbes() =>
        GetGameProcesses = () => DefaultGetGameProcesses(IsProcessElevated);

    public Func<IReadOnlyList<NpcapGameProcess>> GetGameProcesses { get; set; }

    public Func<IReadOnlySet<ushort>> GetActiveUdpPorts { get; set; } = DefaultGetActiveUdpPorts;

    public Func<IReadOnlyCollection<int>, IReadOnlySet<ushort>> GetUdpPortsForPids { get; set; } =
        DefaultGetUdpPortsForPids;

    public Func<bool> IsNpcapInstalled { get; set; } = () => NpcapDetector.IsInstalled();

    public Func<bool> IsWpcapAvailable { get; set; } = DefaultIsWpcapAvailable;

    public Func<int, bool> IsProcessElevated { get; set; } = DefaultIsProcessElevated;

    public Func<bool> IsCurrentProcessElevated { get; set; } =
        () => DefaultIsProcessElevated(Environment.ProcessId);

    public TimeSpan NoTrafficTimeout { get; set; } = TimeSpan.FromSeconds(12);

    public Func<TimeSpan, CancellationToken, Task> WaitForNoTraffic { get; set; } =
        (delay, token) => Task.Delay(delay, token);

    internal Func<IReadOnlyList<INpcapDevice>> EnumerateDevices { get; set; } =
        DefaultEnumerateDevices;

    private static readonly string[] GameProcessNames = ["Albion-Online", "AlbionOnline"];

    internal static IReadOnlyList<NpcapGameProcess> DefaultGetGameProcesses(Func<int, bool> isElevated)
    {
        var games = new List<NpcapGameProcess>();
        var seen = new HashSet<int>();
        foreach (var name in GameProcessNames)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (seen.Add(process.Id))
                        games.Add(new NpcapGameProcess(process.Id, process.ProcessName, isElevated(process.Id)));
                }
            }
        }
        return games;
    }

    internal static IReadOnlySet<ushort> DefaultGetActiveUdpPorts()
    {
        var ports = new HashSet<ushort>();
        try
        {
            foreach (var endpoint in IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners())
                ports.Add((ushort)endpoint.Port);
        }
        catch (Exception exception)
        {
            CaptureLog.WriteWarn(typeof(NpcapCaptureBackend),
                $"Could not read active UDP listeners: {exception.Message}");
        }
        return ports;
    }

    /// <summary>
    /// Walks both IPv4 and IPv6 UDP owner tables from iphlpapi.dll and returns the
    /// local UDP ports owned by the given PIDs. Local ports are in network byte order.
    /// </summary>
    internal static IReadOnlySet<ushort> DefaultGetUdpPortsForPids(IReadOnlyCollection<int> pids)
    {
        var ports = new HashSet<ushort>();
        if (pids.Count == 0) return ports;
        var pidSet = pids.ToHashSet();
        try
        {
            ReadUdpTable(AfInet, pidSet, ports);
            ReadUdpTable(AfInet6, pidSet, ports);
        }
        catch (Exception exception)
        {
            CaptureLog.WriteWarn(typeof(NpcapCaptureBackend),
                $"Could not read the Windows UDP owner table: {exception.Message}");
        }
        return ports;
    }

    internal static bool DefaultIsWpcapAvailable()
    {
        try
        {
            if (!NativeLibrary.TryLoad("wpcap.dll", out var handle)) return false;
            NativeLibrary.Free(handle);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Windows TokenElevation for a PID; false when the query is unavailable.</summary>
    internal static bool DefaultIsProcessElevated(int pid)
    {
        var processHandle = IntPtr.Zero;
        var tokenHandle = IntPtr.Zero;
        try
        {
            processHandle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
            if (processHandle == IntPtr.Zero) return false;
            if (!OpenProcessToken(processHandle, TokenQuery, out tokenHandle)) return false;
            return GetTokenInformation(tokenHandle, TokenElevationClass, out var elevation,
                Marshal.SizeOf<TokenElevation>(), out _) && elevation.TokenIsElevated != 0;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (tokenHandle != IntPtr.Zero) CloseHandle(tokenHandle);
            if (processHandle != IntPtr.Zero) CloseHandle(processHandle);
        }
    }

    internal static IReadOnlyList<INpcapDevice> DefaultEnumerateDevices()
    {
        var list = new List<INpcapDevice>();
        var devices = LibPcapLiveDeviceList.New();
        foreach (var device in devices)
        {
            // Loopback-only adapters are still included: no address means the adapter is down.
            if (device.Addresses.Count == 0 && !device.Loopback) continue;
            list.Add(new LibPcapDeviceAdapter(device));
        }
        if (list.Count == 0)
        {
            foreach (var device in devices)
                list.Add(new LibPcapDeviceAdapter(device));
        }
        return list;
    }

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int UdpTableOwnerPid = 1;
    private const uint NoError = 0;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationClass = 20;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable, ref int pdwSize, [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        int ulAf, int TableClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess,
        out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass,
        out TokenElevation TokenInformation, int TokenInformationLength, out int ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevation
    {
        public uint TokenIsElevated;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibUdpRowOwnerPid
    {
        public uint LocalAddress;
        public uint LocalPort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibUdp6RowOwnerPid
    {
        public uint LocalAddress0;
        public uint LocalAddress1;
        public uint LocalAddress2;
        public uint LocalAddress3;
        public uint LocalScopeId;
        public uint LocalPort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibUdpTableHeader
    {
        public uint NumEntries;
    }

    private static void ReadUdpTable(int addressFamily, HashSet<int> pids, HashSet<ushort> ports)
    {
        // First call returns ERROR_INSUFFICIENT_BUFFER and the required buffer size.
        var size = 0;
        var result = GetExtendedUdpTable(IntPtr.Zero, ref size, false, addressFamily, UdpTableOwnerPid);
        if (result != NoError && size <= 0) return;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            result = GetExtendedUdpTable(buffer, ref size, false, addressFamily, UdpTableOwnerPid);
            if (result != NoError) return;

            var count = (int)Marshal.PtrToStructure<MibUdpTableHeader>(buffer).NumEntries;
            var rowSize = addressFamily == AfInet
                ? Marshal.SizeOf<MibUdpRowOwnerPid>()
                : Marshal.SizeOf<MibUdp6RowOwnerPid>();
            var headerSize = Marshal.SizeOf<MibUdpTableHeader>();
            // MIB_UDPTABLE_OWNER_PID / MIB_UDP6TABLE_OWNER_PID pack rows at DWORD alignment
            // immediately after dwNumEntries; all members are DWORD-sized so headerSize is 4.
            var firstRow = IntPtr.Add(buffer, headerSize);
            for (var i = 0; i < count; i++)
            {
                var row = IntPtr.Add(firstRow, i * rowSize);
                uint owner;
                uint rawPort;
                if (addressFamily == AfInet)
                {
                    var entry = Marshal.PtrToStructure<MibUdpRowOwnerPid>(row);
                    owner = entry.OwningPid;
                    rawPort = entry.LocalPort;
                }
                else
                {
                    var entry = Marshal.PtrToStructure<MibUdp6RowOwnerPid>(row);
                    owner = entry.OwningPid;
                    rawPort = entry.LocalPort;
                }
                if (!pids.Contains((int)owner)) continue;
                // dwLocalPort is big-endian (network byte order).
                ports.Add((ushort)(((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF)));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}

/// <summary>Device seam so packet capture can be driven deterministically in tests.</summary>
internal interface INpcapDevice : IDisposable
{
    string Name { get; }

    LinkLayers LinkType { get; }

    void Open(DeviceConfiguration configuration);

    string? Filter { get; set; }

    void StartCapture(Action<byte[]> onFrame);

    void StopCapture();
}

/// <summary>SharpPcap live-device adapter; StartCapture runs its loop on a worker task.</summary>
internal sealed class LibPcapDeviceAdapter(ILiveDevice device) : INpcapDevice
{
    private PacketArrivalEventHandler? _onArrival;
    private int _stopped;

    public string Name => device.Name;

    public LinkLayers LinkType => device.LinkType;

    public void Open(DeviceConfiguration configuration) => device.Open(configuration);

    public string? Filter
    {
        get => device.Filter;
        set => device.Filter = value ?? string.Empty;
    }

    public void StartCapture(Action<byte[]> onFrame)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        _onArrival = (_, capture) =>
        {
            try { onFrame(capture.Data.ToArray()); }
            catch (Exception exception) { CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception); }
        };
        device.OnPacketArrival += _onArrival;
        device.StartCapture();
    }

    public void StopCapture()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        if (_onArrival is not null)
        {
            device.OnPacketArrival -= _onArrival;
            _onArrival = null;
        }
        try { device.StopCapture(); }
        catch (Exception exception) { CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception); }
        device.Close();
    }

    public void Dispose()
    {
        StopCapture();
        device.Dispose();
    }
}

/// <summary>
/// Real Npcap capture backend. Finds the Albion process and its local UDP endpoints,
/// opens the active Npcap adapters with a port-scoped BPF filter and forwards UDP
/// payloads that begin with a Photon frame straight to <c>onPayload</c>.
/// </summary>
public sealed class NpcapCaptureBackend : ICaptureBackend
{
    public const string GameNotRunningMessage =
        "Albion Online is not running; start the game or switch to manual mode";

    public const string NpcapUnavailableMessage =
        "Npcap is not installed or could not be opened; install the official Npcap from " +
        NpcapDetector.OfficialPage + " (admin once) and restart AlbionProfit.";

    public const string ElevatedGameMessage =
        "Albion Online is running elevated while AlbionProfit is not; restart the game " +
        "without administrator rights or run AlbionProfit elevated so Npcap can read its traffic.";

    internal const string NoTrafficMessagePrefix = "No Albion traffic seen on the selected Npcap device";

    private const int MaxFilterPorts = 32;
    private const int MinPhotonHeaderLength = 12;

    private readonly NpcapBackendProbes _probes;
    private readonly object _gate = new();
    private readonly List<INpcapDevice> _devices = [];
    private Action<byte[]>? _onPayload;
    private CancellationTokenSource? _watchdogCts;
    private int _generation;
    private int _sawTraffic;
    private int _warnedNoTraffic;
    private int _disposed;

    public NpcapCaptureBackend() : this(new NpcapBackendProbes()) { }

    public NpcapCaptureBackend(NpcapBackendProbes probes)
    {
        _probes = probes ?? throw new ArgumentNullException(nameof(probes));
    }

    /// <summary>Raised once when the no-traffic watchdog fires; for diagnostics/tests.</summary>
    internal event EventHandler<string>? NoTrafficWarning;

    public CaptureStartResult Start(Action<byte[]> onPayload)
    {
        ArgumentNullException.ThrowIfNull(onPayload);
        lock (_gate)
        {
            if (_disposed != 0)
                return FailWarn("Npcap capture backend has been disposed.");
            StopCore();
            return StartCore(onPayload, ++_generation);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            ++_generation;
            StopCore();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
    }

    private CaptureStartResult StartCore(Action<byte[]> onPayload, int generation)
    {
        IReadOnlyList<NpcapGameProcess> games;
        try { games = _probes.GetGameProcesses(); }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception);
            return CaptureStartResult.Failed(GameNotRunningMessage);
        }
        if (games.Count == 0) return FailWarn(GameNotRunningMessage);

        bool currentElevated;
        try { currentElevated = _probes.IsCurrentProcessElevated(); }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception);
            return CaptureStartResult.Failed(ElevatedGameMessage);
        }
        if (!currentElevated && games.Any(game => game.IsElevated))
            return FailWarn(ElevatedGameMessage);

        bool installed;
        bool wpcap;
        try
        {
            installed = _probes.IsNpcapInstalled();
            wpcap = _probes.IsWpcapAvailable();
        }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception);
            return CaptureStartResult.Failed(NpcapUnavailableMessage);
        }
        if (!installed || !wpcap)
        {
            CaptureLog.WriteWarn(typeof(NpcapCaptureBackend),
                $"Npcap unavailable (installed={installed}, wpcap.dll={wpcap}).");
            return CaptureStartResult.Failed(NpcapUnavailableMessage);
        }

        IReadOnlySet<ushort> activePorts;
        IReadOnlySet<ushort> ownedPorts;
        try
        {
            activePorts = _probes.GetActiveUdpPorts();
            ownedPorts = _probes.GetUdpPortsForPids(games.Select(game => game.Id).Distinct().ToArray());
        }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception);
            return CaptureStartResult.Failed(NpcapUnavailableMessage);
        }
        var ports = SelectPorts(activePorts, ownedPorts);
        if (ports.Count == 0)
            return FailWarn("Albion Online has no active local UDP endpoints; start the game and enter a server.");

        var filter = BuildUdpFilter(ports);
        var configuration = CreateDeviceConfiguration();
        IReadOnlyList<INpcapDevice> candidates;
        try { candidates = _probes.EnumerateDevices(); }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception);
            return CaptureStartResult.Failed(NpcapUnavailableMessage);
        }
        if (candidates.Count == 0)
        {
            CaptureLog.WriteWarn(typeof(NpcapCaptureBackend), "No active Npcap adapters were found.");
            return CaptureStartResult.Failed(NpcapUnavailableMessage);
        }

        // Set before starting devices: a synchronous test packet source may emit immediately.
        Volatile.Write(ref _onPayload, onPayload);
        Volatile.Write(ref _sawTraffic, 0);
        Volatile.Write(ref _warnedNoTraffic, 0);

        Exception? lastFailure = null;
        foreach (var device in candidates)
        {
            if (generation != Volatile.Read(ref _generation))
            {
                DisposeDevices(candidates);
                return FailWarn("Npcap capture was stopped during startup.");
            }
            try
            {
                device.Open(configuration);
                device.Filter = filter;
                var linkType = device.LinkType;
                device.StartCapture(frame => HandleFrame(frame, linkType, ports));
                _devices.Add(device);
            }
            catch (Exception exception)
            {
                lastFailure = exception;
                CaptureLog.WriteWarn(typeof(NpcapCaptureBackend),
                    $"Could not open or start Npcap device: {exception.Message}");
                try { device.Dispose(); }
                catch (Exception disposeFailure) { CaptureLog.WriteError(typeof(NpcapCaptureBackend), disposeFailure); }
            }
        }
        if (_devices.Count == 0)
        {
            if (lastFailure is not null) CaptureLog.WriteError(typeof(NpcapCaptureBackend), lastFailure);
            return CaptureStartResult.Failed(NpcapUnavailableMessage);
        }

        StartNoTrafficWatchdog(generation);
        return CaptureStartResult.Ok(_devices.Count);
    }

    private void HandleFrame(byte[] frame, LinkLayers linkType, IReadOnlySet<ushort> ports)
    {
        var onPayload = Volatile.Read(ref _onPayload);
        if (onPayload is null) return;
        try
        {
            var payload = TryExtractPhotonPayload(linkType, frame, ports);
            if (payload is null) return;
            Volatile.Write(ref _sawTraffic, 1);
            onPayload(payload);
        }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception);
        }
    }

    /// <summary>
    /// Pure frame-to-payload filter: requires UDP on one of the game's local ports and
    /// a Photon-like length prefix. Reassembly is deliberately absent.
    /// </summary>
    internal static byte[]? TryExtractPhotonPayload(
        LinkLayers linkType, byte[] frame, IReadOnlySet<ushort> ports)
    {
        if (frame is null || frame.Length == 0 || ports.Count == 0) return null;
        try
        {
            var packet = Packet.ParsePacket(linkType, frame);
            var udp = packet.Extract<UdpPacket>();
            if (udp is null) return null;
            if (!ports.Contains(udp.SourcePort) && !ports.Contains(udp.DestinationPort)) return null;
            var payload = udp.PayloadData;
            if (payload is null || payload.Length < MinPhotonHeaderLength) return null;
            if (!PhotonPacketFramer.TryReadPacketLength(payload, out var packetLength)) return null;
            if (packetLength <= 0 || packetLength > payload.Length) return null;
            return (byte[])payload.Clone();
        }
        catch (Exception)
        {
            // A malformed or truncated capture frame is routine; never throw on the capture thread.
            return null;
        }
    }

    /// <summary>
    /// Builds a silent, port-only BPF filter with no paths, adapter names or extra args.
    /// </summary>
    internal static string BuildUdpFilter(IEnumerable<ushort> ports)
    {
        var sorted = ports.Distinct().OrderBy(port => port).Take(MaxFilterPorts);
        var terms = sorted.Select(port => $"port {port}").ToArray();
        return terms.Length == 0 ? string.Empty : $"udp and ({string.Join(" or ", terms)})";
    }

    /// <summary>Silent device configuration: no remote credentials, monitor or link override.</summary>
    internal static DeviceConfiguration CreateDeviceConfiguration() => new()
    {
        Mode = DeviceModes.Promiscuous,
        ReadTimeout = 1000,
        Snaplen = 65535
    };

    private static IReadOnlySet<ushort> SelectPorts(
        IReadOnlySet<ushort> activePorts, IReadOnlySet<ushort> ownedPorts)
    {
        if (activePorts.Count == 0) return ownedPorts;
        // The PID owner table is authoritative; the active listener list corroborates it
        // but can miss IPv6 ephemeral sockets, so keep the owned ports when no overlap exists.
        var matched = ownedPorts.Where(activePorts.Contains).ToHashSet();
        return matched.Count > 0 ? matched : ownedPorts;
    }

    private void StartNoTrafficWatchdog(int generation)
    {
        var cts = new CancellationTokenSource();
        _watchdogCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try { await _probes.WaitForNoTraffic(_probes.NoTrafficTimeout, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (Exception exception)
            {
                CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception);
                return;
            }
            if (token.IsCancellationRequested || generation != Volatile.Read(ref _generation)) return;
            if (Volatile.Read(ref _sawTraffic) != 0) return;
            if (Interlocked.Exchange(ref _warnedNoTraffic, 1) != 0) return;
            var seconds = Math.Max(1, (int)Math.Round(_probes.NoTrafficTimeout.TotalSeconds));
            var message = $"{NoTrafficMessagePrefix} within {seconds}s. " +
                          "Check that Albion Online is running on this network and Npcap can capture its traffic.";
            CaptureLog.WriteWarn(typeof(NpcapCaptureBackend), message);
            NoTrafficWarning?.Invoke(this, message);
        });
    }

    private void StopCore()
    {
        var cts = _watchdogCts;
        _watchdogCts = null;
        cts?.Cancel();
        cts?.Dispose();
        Volatile.Write(ref _onPayload, null);
        foreach (var device in _devices)
        {
            try { device.StopCapture(); }
            catch (Exception exception) { CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception); }
            try { device.Dispose(); }
            catch (Exception exception) { CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception); }
        }
        _devices.Clear();
    }

    private static void DisposeDevices(IEnumerable<INpcapDevice> devices)
    {
        foreach (var device in devices)
        {
            try { device.Dispose(); }
            catch (Exception exception) { CaptureLog.WriteError(typeof(NpcapCaptureBackend), exception); }
        }
    }

    private static CaptureStartResult FailWarn(string message)
    {
        CaptureLog.WriteWarn(typeof(NpcapCaptureBackend), message);
        return CaptureStartResult.Failed(message);
    }
}
