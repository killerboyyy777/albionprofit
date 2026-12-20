using AlbionProfit.App.Capture;

namespace AlbionProfit.App.Services;

/// <summary>
/// Starts capture at launch when enabled, and never auto-restarts it after the
/// user explicitly stops it during the current run. A missing or denied backend
/// is reported through Status and leaves the rest of the toolkit usable.
/// </summary>
public sealed class CaptureAutoStart
{
    private readonly CaptureHost _host;
    private bool _manuallyStopped;

    public CaptureAutoStart(CaptureHost host) =>
        _host = host ?? throw new ArgumentNullException(nameof(host));

    /// <summary>Why capture is running, stopped, or unavailable.</summary>
    public string Status { get; private set; } = "Capture has not been started.";

    public bool TryStart(bool enabled)
    {
        if (_manuallyStopped)
        {
            Status = "Capture stopped manually; start it again from Settings.";
            return false;
        }
        if (!enabled)
        {
            Status = "Capture at launch is turned off.";
            return false;
        }
        if (_host.IsRunning) return true;

        try
        {
            // No network, registry or elevated probe here: Start only consults the
            // registered backend factories and returns a failure result when absent.
            var result = _host.Start();
            Status = result.Success ? result.Message : $"Capture unavailable: {result.Message}";
            return result.Success;
        }
        catch (Exception exception)
        {
            // A broken backend must never abort startup or block the UI thread.
            Status = $"Capture unavailable: {exception.Message}";
            return false;
        }
    }

    public void ManualStop()
    {
        _manuallyStopped = true;
        try { _host.Stop(); }
        catch (Exception exception) { Status = $"Capture stop failed: {exception.Message}"; return; }
        Status = "Capture stopped manually; start it again from Settings.";
    }

    public bool ManualStart()
    {
        _manuallyStopped = false;
        return TryStart(enabled: true);
    }
}
