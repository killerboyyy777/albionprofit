// PacketProvider abstraction adapted from Statistics Analysis
// (Triky313/AlbionOnline-StatisticsAnalysis), GPL-3.0.
namespace AlbionProfit.App.Capture;

public enum CaptureProviderKind
{
    Sockets = 1,
    Npcap = 2
}

public sealed record CaptureStartResult(bool Success, int SourceCount, string Message)
{
    public static CaptureStartResult Ok(int count) => new(true, count, $"{count} capture source(s) active");

    public static CaptureStartResult Failed(string message) => new(false, 0, message);
}

/// <summary>A packet source: Npcap backend, raw sockets backend, or a test fake.</summary>
public interface IPacketProvider
{
    bool IsRunning { get; }

    event EventHandler? GameDataDetected;

    CaptureStartResult Start();

    void Stop();
}

/// <summary>Backend seam. The ported sharp-pcap/raw-socket implementation plugs in here.</summary>
public interface ICaptureBackend : IDisposable
{
    CaptureStartResult Start(Action<byte[]> onPayload);

    void Stop();
}

/// <summary>Provider that wraps a capture backend and feeds parsed packets to PhotonParser.</summary>
public sealed class BackendPacketProvider : IPacketProvider
{
    private readonly ICaptureBackend _backend;
    private readonly Action<byte[]> _onPayload;
    private int _reported;

    public BackendPacketProvider(ICaptureBackend backend, Action<byte[]> onPayload)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _onPayload = onPayload ?? throw new ArgumentNullException(nameof(onPayload));
    }

    public bool IsRunning { get; private set; }

    public event EventHandler? GameDataDetected;

    public CaptureStartResult Start()
    {
        var result = _backend.Start(_onPayload);
        IsRunning = result.Success;
        if (result.Success) ReportGameDataDetected();
        return result;
    }

    public void Stop()
    {
        _backend.Stop();
        IsRunning = false;
    }

    /// <summary>Called by a backend when it sees Albion traffic on the capture ports.</summary>
    public void ReportGameDataDetected()
    {
        if (Interlocked.Exchange(ref _reported, 1) == 0)
            GameDataDetected?.Invoke(this, EventArgs.Empty);
    }

    public void ResetDetection() => Interlocked.Exchange(ref _reported, 0);
}

/// <summary>Test provider; can replay recorded Photon payloads without Npcap or the game.</summary>
public sealed class FakePacketProvider : IPacketProvider
{
    public bool IsRunning { get; private set; }

    public event EventHandler? GameDataDetected;

    public CaptureStartResult Start()
    {
        IsRunning = true;
        GameDataDetected?.Invoke(this, EventArgs.Empty);
        return CaptureStartResult.Ok(1);
    }

    public void Stop() => IsRunning = false;

    public void EmitGameDataDetected() => GameDataDetected?.Invoke(this, EventArgs.Empty);
}
