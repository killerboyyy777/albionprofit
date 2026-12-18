namespace AlbionProfit.App.Capture;

/// <summary>
/// Owns provider selection (Npcap or raw sockets), lifecycle and the status events
/// that drive the header dots. The actual capture backend is injected, so the host
/// is fully testable without Npcap, administrator rights or a running game.
/// Provider callbacks arrive on capture threads, so all status fields are guarded.
/// </summary>
public sealed class CaptureHost : IDisposable
{
    private readonly IEventBus _bus;
    private readonly CaptureReceiver _receiver;
    private readonly Dictionary<CaptureProviderKind, Func<IPacketProvider>> _factories = [];
    private readonly object _statusGate = new();
    private IPacketProvider? _provider;
    private bool _gameDataDetected;
    private string _server = "europe";
    private string _character = "";

    public CaptureHost(IEventBus bus, CaptureReceiver receiver)
    {
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
        _receiver = receiver ?? throw new ArgumentNullException(nameof(receiver));
    }

    public event EventHandler<CaptureStatusEvent>? StatusChanged;

    public CaptureProviderKind SelectedProvider { get; set; } = CaptureProviderKind.Npcap;

    public bool IsRunning
    {
        get { lock (_statusGate) return _provider?.IsRunning ?? false; }
    }

    public void RegisterProvider(CaptureProviderKind kind, Func<IPacketProvider> factory) =>
        _factories[kind] = factory ?? throw new ArgumentNullException(nameof(factory));

    public CaptureStartResult Start()
    {
        if (!_factories.TryGetValue(SelectedProvider, out var factory))
            return CaptureStartResult.Failed($"No {SelectedProvider} capture backend is available.");

        lock (_statusGate)
        {
            StopCore();
            _provider = factory();
            _provider.GameDataDetected += Provider_GameDataDetected;
            var result = _provider.Start();
            PublishStatusCore();
            return result;
        }
    }

    public void Stop()
    {
        lock (_statusGate)
        {
            StopCore();
            PublishStatusCore();
        }
    }

    private void StopCore()
    {
        if (_provider is null) return;
        var provider = _provider;
        _provider = null;
        _gameDataDetected = false;
        provider.GameDataDetected -= Provider_GameDataDetected;
        try { provider.Stop(); }
        finally
        {
            if (provider is IDisposable disposable) disposable.Dispose();
        }
    }

    public void UpdateIdentity(string server, string character)
    {
        lock (_statusGate)
        {
            _server = server ?? "europe";
            _character = character ?? "";
            PublishStatusCore();
        }
    }

    public void FeedPayload(byte[] payload) => _receiver.ReceivePacket(payload);

    public CaptureStatusEvent PublishStatus()
    {
        lock (_statusGate) return PublishStatusCore();
    }

    private CaptureStatusEvent PublishStatusCore()
    {
        var status = new CaptureStatusEvent(_gameDataDetected, _server, _character,
            _provider?.IsRunning ?? false, SelectedProvider.ToString());
        StatusChanged?.Invoke(this, status);
        _ = _bus.PublishAsync(status);
        return status;
    }

    private void Provider_GameDataDetected(object? sender, EventArgs e)
    {
        lock (_statusGate)
        {
            _gameDataDetected = true;
            PublishStatusCore();
        }
    }

    public void Dispose() => Stop();
}
