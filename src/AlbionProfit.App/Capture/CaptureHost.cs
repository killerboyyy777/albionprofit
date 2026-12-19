namespace AlbionProfit.App.Capture;

/// <summary>
/// Owns provider selection (Npcap or raw sockets), lifecycle and the status events
/// that drive the header dots. Provider callbacks arrive on capture threads, so all
/// status fields are guarded; observers are invoked only after the lock is released.
/// </summary>
public sealed class CaptureHost : IDisposable
{
    private readonly IEventBus _bus;
    private readonly CaptureReceiver _receiver;
    private readonly Dictionary<CaptureProviderKind, Func<IPacketProvider>> _factories = [];
    private readonly object _statusGate = new();
    private IPacketProvider? _provider;
    private int _generation;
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

        IPacketProvider provider;
        var generation = 0;
        lock (_statusGate)
        {
            StopCore();
            provider = factory();
            _provider = provider;
            provider.GameDataDetected += Provider_GameDataDetected;
            generation = _generation;
        }
        // Providers raise GameDataDetected synchronously from Start(). Calling Start
        // under _statusGate would make that callback (and its blocking UI subscriber)
        // wait on a lock the UI thread also needs: a cross-thread deadlock.
        CaptureStartResult result;
        try { result = provider.Start(); }
        catch (ObjectDisposedException)
        {
            result = CaptureStartResult.Failed("Capture provider was stopped during startup.");
        }

        // A concurrent Stop/Start may have replaced or disposed it while Start ran.
        CaptureStatusEvent? status = null;
        lock (_statusGate)
        {
            if (_generation == generation && ReferenceEquals(_provider, provider)) status = BuildStatus();
        }
        if (status is not null) RaiseStatus(status);
        return result;
    }

    public void Stop()
    {
        CaptureStatusEvent status;
        lock (_statusGate)
        {
            StopCore();
            _generation++;
            status = BuildStatus();
        }
        RaiseStatus(status);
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
        CaptureStatusEvent status;
        lock (_statusGate)
        {
            _server = server ?? "europe";
            _character = character ?? "";
            status = BuildStatus();
        }
        RaiseStatus(status);
    }

    public void FeedPayload(byte[] payload) => _receiver.ReceivePacket(payload);

    public CaptureStatusEvent PublishStatus()
    {
        CaptureStatusEvent status;
        lock (_statusGate) status = BuildStatus();
        RaiseStatus(status);
        return status;
    }

    private CaptureStatusEvent BuildStatus() => new(_gameDataDetected, _server, _character,
        _provider?.IsRunning ?? false, SelectedProvider.ToString());

    private void RaiseStatus(CaptureStatusEvent status)
    {
        // No capture lock is held here: a UI handler may call back into the host.
        StatusChanged?.Invoke(this, status);
        _ = _bus.PublishAsync(status);
    }

    private void Provider_GameDataDetected(object? sender, EventArgs e)
    {
        CaptureStatusEvent status;
        lock (_statusGate)
        {
            _gameDataDetected = true;
            status = BuildStatus();
        }
        RaiseStatus(status);
    }

    public void Dispose() => Stop();
}
