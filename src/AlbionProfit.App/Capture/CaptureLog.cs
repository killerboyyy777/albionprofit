// Adapted from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis),
// AlbionProfit.App.Capture.Diagnostics.DebugConsole, licensed GPL-3.0.
using System.Diagnostics;

namespace AlbionProfit.App.Capture;

/// <summary>
/// Diagnostic sink: a rolling file under %LOCALAPPDATA% so Release builds keep
/// background failures, plus the debugger output when one is attached.
/// </summary>
public static class CaptureLog
{
    private const long MaxFileBytes = 1_000_000;
    private const int RetainedFiles = 3;
    private static readonly object Gate = new();

    public static bool IsAttached => Debugger.IsAttached;

    /// <summary>Most recent error, for an in-app diagnostic line.</summary>
    public static string? LastError { get; private set; }

    public static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AlbionProfit", "logs");

    public static void WriteWarn(Type? source, string message) =>
        Write("WARN", source, message);

    public static void WriteError(Type? source, Exception exception)
    {
        LastError = $"{source?.Name}: {exception.Message}";
        Write("ERROR", source, exception.ToString());
    }

    public static void LogOperationRequest(byte code, Dictionary<byte, object> parameters) =>
        Write("REQUEST", null, $"{code}: {parameters.Count} parameters");

    public static void LogOperationResponse(byte code, short returnCode, string? debugMessage,
        Dictionary<byte, object> parameters) =>
        Write("RESPONSE", null, $"{code}/{returnCode} {debugMessage}: {parameters.Count} parameters");

    public static void LogEvent(byte code, Dictionary<byte, object> parameters) =>
        Write("EVENT", null, $"{code}: {parameters.Count} parameters");

    private static void Write(string level, Type? source, string message)
    {
        var line = $"[{DateTimeOffset.UtcNow:O}] [{level}] {source?.Name}: {message}";
        if (IsAttached) Debug.WriteLine(line);
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(LogDirectory);
                var path = Path.Combine(LogDirectory, "app.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length >= MaxFileBytes)
                {
                    for (var index = RetainedFiles - 1; index >= 1; index--)
                    {
                        var from = Path.Combine(LogDirectory, $"app.{index - 1}.log");
                        var to = Path.Combine(LogDirectory, $"app.{index}.log");
                        if (File.Exists(from))
                        {
                            if (File.Exists(to)) File.Delete(to);
                            File.Move(from, to);
                        }
                    }
                    if (File.Exists(path)) File.Move(path, Path.Combine(LogDirectory, "app.0.log"));
                }
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch (Exception)
        {
            // Diagnostics must never break the caller, even when disk is unavailable.
        }
    }
}
