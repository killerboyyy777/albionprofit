// Adapted from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis),
// AlbionProfit.App.Capture.Diagnostics.DebugConsole, licensed GPL-3.0.
using System.Diagnostics;

namespace AlbionProfit.App.Capture;

/// <summary>Minimal diagnostic sink replacing SA's debug console.</summary>
public static class CaptureLog
{
    public static bool IsAttached => Debugger.IsAttached;

    public static void WriteWarn(Type? source, string message)
    {
        if (IsAttached) Debug.WriteLine($"[WARN] {source?.Name}: {message}");
    }

    public static void WriteError(Type? source, Exception exception)
    {
        if (IsAttached) Debug.WriteLine($"[ERROR] {source?.Name}: {exception}");
    }

    public static void LogOperationRequest(byte code, Dictionary<byte, object> parameters)
    {
        if (IsAttached) Debug.WriteLine($"[REQUEST] {code}: {parameters.Count} parameters");
    }

    public static void LogOperationResponse(byte code, short returnCode, string? debugMessage,
        Dictionary<byte, object> parameters)
    {
        if (IsAttached) Debug.WriteLine($"[RESPONSE] {code}/{returnCode} {debugMessage}: {parameters.Count} parameters");
    }

    public static void LogEvent(byte code, Dictionary<byte, object> parameters)
    {
        if (IsAttached) Debug.WriteLine($"[EVENT] {code}: {parameters.Count} parameters");
    }
}
