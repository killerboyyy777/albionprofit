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
    private string? _lastFailure;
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

    /// <summary>Whether the active backend has seen Albion Online traffic.</summary>
    public bool GameDataDetected
    {
        get { lock (_gate) return _gameDataDetected; }
    }

    /// <summary>Most recent backend failure or diagnostic warning, surfaced in Settings.</summary>
    public string? LastFailure
    {
        get { lock (_gate) return _lastFailure; }
    }

    /// <summary>
    /// Records a delayed backend warning (for example the no-Albion-traffic watchdog)
    /// for the still-active provider, so Settings can surface the specific state.
    /// </summary>
    public void ReportBackendDiagnostic(string message, IPacketProvider? source = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        CaptureStatusEvent status;
        int generation;
        lock (_gate)
        {
            if (source is not null && !ReferenceEquals(_provider, source)) return;
            _lastFailure = CaptureLog.SanitizePaths(message);
            generation = _generation;
            status = BuildStatus();
        }
        RaiseStatusOrdered(status, generation);
    }

    public void RegisterProvider(CaptureProviderKind kind, Func<IPacketProvider> factory) =>
        _factories[kind] = factory ?? throw new ArgumentNullException(nameof(factory));

    public CaptureStartResult Start()
    {
        CaptureLog.ResetOpCodeDiagnostics();
        if (!_factories.TryGetValue(SelectedProvider, out var factory))
        {
            var message = $"No {SelectedProvider} capture backend is available.";
            lock (_gate) _lastFailure = message;
            return CaptureStartResult.Failed(message);
        }

        IPacketProvider? provider = null;
        string? failureMessage = null;
        CaptureStatusEvent? failureStatus = null;
        int generation;
        lock (_gate)
        {
            StopCore();
            generation = ++_generation;
            try
            {
                provider = factory();
            }
            catch (Exception exception)
            {
                // An unavailable backend returns a failed result instead of throwing out
                // of Start, so auto-start and the UI can report the specific reason.
                failureMessage = $"{SelectedProvider} capture unavailable: {CaptureLog.SanitizePaths(exception.Message)}";
                _lastFailure = failureMessage;
                failureStatus = BuildStatus();
            }
            if (provider is not null)
            {
                _provider = provider;
                _inFlight = provider; // Stop must not dispose a provider that Start still owns
                provider.GameDataDetected += Provider_GameDataDetected;
            }
        }
        if (provider is null)
        {
            if (failureStatus is not null) RaiseStatusOrdered(failureStatus, generation);
            return CaptureStartResult.Failed(failureMessage!);
        }

        // Not under _gate: providers raise GameDataDetected synchronously and the UI
        // subscriber may call back into this host.
        CaptureStartResult result;
        try { result = provider.Start(); }
        catch (ObjectDisposedException) { result = CaptureStartResult.Failed("Capture provider was stopped during startup."); }
        catch (Exception exception) { result = CaptureStartResult.Failed(CaptureLog.SanitizePaths(exception.Message)); }

        CaptureStatusEvent? status = null;
        lock (_gate)
        {
            // A later Start may have installed a different in-flight provider; only
            // clear our own marker so StopCore keeps protecting that newer Start.
            if (ReferenceEquals(_inFlight, provider)) _inFlight = null;
            if (_generation == generation && ReferenceEquals(_provider, provider))
            {
                _lastFailure = result.Success ? null : CaptureLog.SanitizePaths(result.Message);
                status = BuildStatus();
            }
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
            _lastFailure = null;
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
