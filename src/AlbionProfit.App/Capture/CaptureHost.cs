namespace AlbionProfit.App.Capture;

/// <summary>
/// Owns provider selection (Npcap or raw sockets), lifecycle and the status events
/// that drive the header dots. Status fields and lifecycle are guarded by one lock;
/// observers are invoked only after it is released, in generation order.
/// </summary>
public sealed class CaptureHost : IDisposable
{
    private readonly IEventBus _bus;
    private readonly CaptureReceiver _receiver;
    private readonly Dictionary<CaptureProviderKind, Func<IPacketProvider>> _factories = [];
    private readonly object _gate = new();
    private readonly object _raiseGate = new();
    private IPacketProvider? _provider;
    private IPacketProvider? _inFlight;
    private int _generation;
    private int _lastRaisedGeneration;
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
        get { lock (_gate) return _provider?.IsRunning ?? false; }
    }

    public void RegisterProvider(CaptureProviderKind kind, Func<IPacketProvider> factory) =>
        _factories[kind] = factory ?? throw new ArgumentNullException(nameof(factory));

    public CaptureStartResult Start()
    {
        if (!_factories.TryGetValue(SelectedProvider, out var factory))
            return CaptureStartResult.Failed($"No {SelectedProvider} capture backend is available.");

        IPacketProvider provider;
        int generation;
        lock (_gate)
        {
            StopCore();
            provider = factory();
            _provider = provider;
            _inFlight = provider; // Stop must not dispose a provider that Start still owns
            provider.GameDataDetected += Provider_GameDataDetected;
            generation = ++_generation;
        }

        // Not under _gate: providers raise GameDataDetected synchronously and the UI
        // subscriber may call back into this host.
        CaptureStartResult result;
        try { result = provider.Start(); }
        catch (ObjectDisposedException) { result = CaptureStartResult.Failed("Capture provider was stopped during startup."); }
        catch (Exception exception) { result = CaptureStartResult.Failed(exception.Message); }

        CaptureStatusEvent? status = null;
        lock (_gate)
        {
            // A later Start may have installed a different in-flight provider; only
            // clear our own marker so StopCore keeps protecting that newer Start.
            if (ReferenceEquals(_inFlight, provider)) _inFlight = null;
            if (_generation == generation && ReferenceEquals(_provider, provider))
                status = BuildStatus();
            else
                StopProvider(provider); // a concurrent Stop happened: it must end stopped/disposed
        }
        if (status is not null) RaiseStatusOrdered(status, generation);
        return result;
    }

    public void Stop()
    {
        CaptureStatusEvent status;
        int generation;
        lock (_gate)
        {
            StopCore();
            generation = ++_generation;
            status = BuildStatus();
        }
        RaiseStatusOrdered(status, generation);
    }

    private void StopCore()
    {
        var provider = _provider;
        _provider = null;
        _gameDataDetected = false;
        if (provider is null || ReferenceEquals(provider, _inFlight)) return;
        StopProvider(provider);
    }

    private void StopProvider(IPacketProvider provider)
    {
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
        int generation;
        lock (_gate)
        {
            _server = server ?? "europe";
            _character = character ?? "";
            generation = _generation;
            status = BuildStatus();
        }
        RaiseStatusOrdered(status, generation);
    }

    public void FeedPayload(byte[] payload) => _receiver.ReceivePacket(payload);

    public CaptureStatusEvent PublishStatus()
    {
        CaptureStatusEvent status;
        int generation;
        lock (_gate)
        {
            generation = _generation;
            status = BuildStatus();
        }
        RaiseStatusOrdered(status, generation);
        return status;
    }

    private CaptureStatusEvent BuildStatus() => new(_gameDataDetected, _server, _character,
        _provider?.IsRunning ?? false, SelectedProvider.ToString());

    /// <summary>Drops statuses that were superseded by a later Start/Stop before raising.</summary>
    private void RaiseStatusOrdered(CaptureStatusEvent status, int generation)
    {
        lock (_raiseGate)
        {
            if (generation < _lastRaisedGeneration) return;
            _lastRaisedGeneration = generation;
        }
        StatusChanged?.Invoke(this, status);
        _ = _bus.PublishAsync(status);
    }

    private void Provider_GameDataDetected(object? sender, EventArgs e)
    {
        CaptureStatusEvent status;
        int generation;
        lock (_gate)
        {
            _gameDataDetected = true;
            generation = _generation;
            status = BuildStatus();
        }
        RaiseStatusOrdered(status, generation);
    }

    public void Dispose() => Stop();
}
