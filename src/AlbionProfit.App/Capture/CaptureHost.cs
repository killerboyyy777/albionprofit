namespace AlbionProfit.App.Capture;

/// <summary>
/// Owns provider selection (Npcap or raw sockets), lifecycle and the status events
/// that drive the header dots. The actual capture backend is injected, so the host
/// is fully testable without Npcap, administrator rights or a running game.
/// </summary>
public sealed class CaptureHost : IDisposable
{
    private readonly IEventBus _bus;
    private readonly CaptureReceiver _receiver;
    private readonly Dictionary<CaptureProviderKind, Func<IPacketProvider>> _factories = [];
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

    public bool IsRunning => _provider?.IsRunning ?? false;

    public void RegisterProvider(CaptureProviderKind kind, Func<IPacketProvider> factory) =>
        _factories[kind] = factory ?? throw new ArgumentNullException(nameof(factory));

    public CaptureStartResult Start()
    {
        Stop();
        if (!_factories.TryGetValue(SelectedProvider, out var factory))
            return CaptureStartResult.Failed($"No {SelectedProvider} capture backend is available.");

        _provider = factory();
        _provider.GameDataDetected += Provider_GameDataDetected;
        var result = _provider.Start();
        PublishStatus();
        return result;
    }

    public void Stop()
    {
        if (_provider is null) return;
        _provider.GameDataDetected -= Provider_GameDataDetected;
        _provider.Stop();
        _provider = null;
        _gameDataDetected = false;
        PublishStatus();
    }

    public void UpdateIdentity(string server, string character)
    {
        _server = server;
        _character = character;
        PublishStatus();
    }

    public void FeedPayload(byte[] payload) => _receiver.ReceivePacket(payload);

    public CaptureStatusEvent PublishStatus()
    {
        var status = new CaptureStatusEvent(_gameDataDetected, _server, _character, IsRunning, SelectedProvider.ToString());
        StatusChanged?.Invoke(this, status);
        _ = _bus.PublishAsync(status);
        return status;
    }

    private void Provider_GameDataDetected(object? sender, EventArgs e)
    {
        _gameDataDetected = true;
        PublishStatus();
    }

    public void Dispose() => Stop();
}
