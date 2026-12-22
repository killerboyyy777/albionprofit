// Adapted from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis),
// AlbionProfit.App.Capture.Diagnostics.DebugConsole, licensed GPL-3.0.
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace AlbionProfit.App.Capture;

/// <summary>
/// Storage for the most recent diagnostic error. A test can inject a fresh sink so
/// a class running in parallel cannot overwrite another class's LastError assertion.
/// </summary>
public interface ICaptureErrorSink
{
    string? LastError { get; }

    void SetLastError(string? message);
}

internal sealed class CaptureErrorSink : ICaptureErrorSink
{
    private string? _lastError;

    public string? LastError => Volatile.Read(ref _lastError);

    public void SetLastError(string? message) => Volatile.Write(ref _lastError, message);
}

/// <summary>
/// Diagnostic sink: a rolling file under %LOCALAPPDATA% so Release builds keep
/// background failures, plus the debugger output when one is attached.
/// </summary>
public static class CaptureLog
{
    private const long MaxFileBytes = 1_000_000;
    private const int RetainedFiles = 3;
    private static readonly object Gate = new();
    private static readonly object OpCodeGate = new();
    private static readonly Dictionary<(string Kind, byte Code), (int Count, string Shapes)> DistinctOpCodes = [];
    private static readonly bool IsTestHost = DetectTestHost();
    private static Action<string>? _diagnosticObserver;

    /// <summary>
    /// Optional observer for emitted diagnostic lines. Tests subscribe to assert the
    /// live op-code diagnostics without writing to the user's rolling app.log.
    /// </summary>
    internal static Action<string>? DiagnosticObserver
    {
        get => Volatile.Read(ref _diagnosticObserver);
        set => Volatile.Write(ref _diagnosticObserver, value);
    }

    /// <summary>Captures diagnostic lines emitted while an action runs (headless test helper).</summary>
    internal static IReadOnlyList<string> CaptureDiagnostics(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var lines = new List<string>();
        var previous = DiagnosticObserver;
        DiagnosticObserver = lines.Add;
        try { action(); }
        finally { DiagnosticObserver = previous; }
        return lines;
    }

    // URLs are passed through unchanged (never rewritten as drive paths); the rest match
    // Windows drive/UNC paths in exception messages. The quoted branch keeps embedded
    // spaces (e.g. 'C:\Program Files\...\app.db'); the unquoted .ext branch is non-greedy
    // up to a final .\ext so "Could not open C:\a\b.db failed" keeps " failed", and its
    // (?!\\) guard stops a dotted directory such as v1.2\file from being read as an
    // extension. The noext fallback handles an unquoted drive or UNC path with no real
    // extension and consumes through its last separator, so only the final segment survives
    // while trailing prose stays (e.g. "C:\Program Files\MyApp\data failed" -> "data failed";
    // "\\server\share\My Docs\file failed" -> "file failed"). Its prefix stops before a
    // second drive/UNC path so inter-path prose such as "failed:" is not swallowed along
    // with the first path. The dir branch handles a single-segment drive directory whose
    // path ends in a separator (e.g. "C:\Program Files\") so that separator is absorbed too,
    // with the same stop-before-another-path guard. The bare branch still catches the
    // remaining unquoted path-like tokens. A match is always replaced by its final path
    // segment only.
    private static readonly Regex AbsolutePathToken = new(
        @"(?<url>(?:https?|ftp|file)://[^\s'""<>,;]+)|(?<quoted>['""])(?<path>(?:[A-Za-z]:[\\/]|\\\\)[^'""]+)\k<quoted>|(?<unquoted>[A-Za-z]:[\\/][^'""\r\n,;)]+?\.[A-Za-z0-9]{1,8}\b(?!\\))|(?<noextd>[A-Za-z]:[\\/](?:(?![A-Za-z]:[\\/]|\\\\)[^'""\r\n,;])*[\\/](?:(?![A-Za-z]:[\\/])[^""\r\n,;)\\])+(?![\\/]{2}[A-Za-z])[\\/]*)|(?<noextu>\\\\[^\\/\s]+[\\/][^\\/\s]+(?:(?:\\\\[\\/]?)|(?![A-Za-z]:[\\/]|\\\\)[^'""\r\n,;])*[\\/](?:(?![A-Za-z]:[\\/])[^""\r\n,;)\\])+(?![\\/]{2}[A-Za-z])[\\/]*)|(?<dir>[A-Za-z]:[\\/](?:(?![A-Za-z]:[\\/]|\\\\)[^'""\r\n,;])*[\\/](?!\\))|(?<rel>[A-Za-z]:(?![\\/])[^""\r\n,;\s]+[\\/]?[^""\r\n,;)\s]*)|(?<bare>(?:[A-Za-z]:[\\/]|\\\\)[^\s'""<>|\r\n]+)|(?<root>[A-Za-z]:[\\/]+)",
        RegexOptions.Compiled);

    private static ICaptureErrorSink _errorSink = new CaptureErrorSink();

    public static bool IsAttached => Debugger.IsAttached;

    /// <summary>
    /// The sink behind <see cref="LastError"/>. Tests replace it for the duration of
    /// a test and restore it afterwards, so a global error from an unrelated class
    /// cannot leak into a per-test assertion.
    /// </summary>
    internal static ICaptureErrorSink ErrorSink
    {
        get => Volatile.Read(ref _errorSink);
        set => Volatile.Write(ref _errorSink, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Most recent error, for an in-app diagnostic line.</summary>
    public static string? LastError => ErrorSink.LastError;

    public static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AlbionProfit", "logs");

    public static void WriteWarn(Type? source, string message) =>
        Write("WARN", source, message);

    public static void WriteError(Type? source, Exception exception)
    {
        // Exception.ToString() carries absolute user paths and a full stack trace;
        // neither belongs in the rolling app.log or the in-app diagnostic line. Only
        // the debugger gets the untouched detail.
        var message = $"{exception.GetType().Name}: {SanitizePaths(exception.Message)}";
        ErrorSink.SetLastError($"{source?.Name}: {message}");
        Write("ERROR", source, message);
        if (IsAttached) Debug.WriteLine($"[ERROR-DETAIL] {source?.Name}: {exception}");
    }

    /// <summary>
    /// Reduces every absolute path-like token in a message to its final path segment,
    /// so an IO/provider failure never writes a drive letter or user directory to a log.
    /// </summary>
    internal static string SanitizePaths(string message)
    {
        if (string.IsNullOrEmpty(message)) return message;
        return AbsolutePathToken.Replace(message, match =>
        {
            // URLs are not file paths: keep the scheme, host and path untouched.
            if (match.Groups["url"].Success) return match.Value;
            var token = match.Groups["path"].Success ? match.Groups["path"].Value : match.Value;
            var trimmed = token.TrimEnd('\\', '/');
            // Split on separators directly: Path.GetFileName treats a UNC share root as a
            // directory, which can leave a dangling character after a doubled separator.
            var last = trimmed.LastIndexOfAny(['\\', '/']);
            var fileName = last >= 0 ? trimmed[(last + 1)..] : trimmed;
            // A root-only path ("C:\", "\\server\share") has no file name: drop the whole
            // token rather than echoing the drive/share, and never leave a trailing separator.
            if (string.IsNullOrEmpty(fileName)
                || (fileName.Length == 2 && fileName[1] == ':' && char.IsLetter(fileName[0]))
                // A UNC root has no file: \\server or \\server\share must be dropped whole.
                || (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
                    && trimmed[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Length <= 2))
                return string.Empty;
            // A drive-relative token has no separator: strip the drive prefix itself.
            if (match.Groups["rel"].Success && fileName.Length > 2 && fileName[1] == ':')
                return fileName[2..];
            return fileName;
        });
    }

    /// <summary>
    /// Emits each distinct (kind, op code) once per capture session at debug level,
    /// with its ordered parameter shapes (value type and length only, never parameter
    /// content) and the running op-code counter. This is how live login validates
    /// decoded op codes and identifies which parameter key carries a
    /// character-name-shaped string.
    /// </summary>
    public static void LogOperationRequest(byte code, Dictionary<byte, object> parameters) =>
        LogOpCode("REQUEST", code, null, null, parameters);

    public static void LogOperationResponse(byte code, short returnCode, string? debugMessage,
        Dictionary<byte, object> parameters) =>
        LogOpCode("RESPONSE", code, returnCode, debugMessage, parameters);

    public static void LogEvent(byte code, Dictionary<byte, object> parameters) =>
        LogOpCode("EVENT", code, null, null, parameters);

    /// <summary>Clears the distinct op-code map at a capture start or character switch.</summary>
    internal static void ResetOpCodeDiagnostics()
    {
        lock (OpCodeGate) DistinctOpCodes.Clear();
    }

    private static void LogOpCode(string kind, byte code, short? returnCode, string? debugMessage,
        Dictionary<byte, object> parameters)
    {
        var shapes = "[" + string.Join(",", parameters.Keys
            .OrderBy(key => key)
            .Select(key => key.ToString(CultureInfo.InvariantCulture) + ":" + DescribeParameterShape(parameters[key]))) + "]";
        string line;
        lock (OpCodeGate)
        {
            // The first occurrence fixes the shape list for this session; later repeats
            // still advance this opcode's running counter but do not spam app.log.
            if (DistinctOpCodes.TryGetValue((kind, code), out var prior))
            {
                DistinctOpCodes[(kind, code)] = (prior.Count + 1, prior.Shapes);
                return;
            }
            DistinctOpCodes[(kind, code)] = (1, shapes);
            var detail = returnCode.HasValue ? $" return={returnCode.Value}" : "";
            if (!string.IsNullOrWhiteSpace(debugMessage)) detail += $" debug={debugMessage}";
            line = $"{kind} code={code} shapes={shapes}{detail} count=1 (distinct={DistinctOpCodes.Count})";
        }
        Write("DEBUG", null, line);
    }

    /// <summary>
    /// Maps a parameter value to a shape token carrying only its type and, for
    /// strings/arrays/dictionaries, its length or count. Parameter values are never
    /// inspected for content or included in the diagnostic line.
    /// </summary>
    private static string DescribeParameterShape(object? value)
    {
        switch (value)
        {
            case null: return "null";
            case string text: return $"string({text.Length.ToString(CultureInfo.InvariantCulture)})";
            case byte[] bytes: return $"bytes({bytes.Length.ToString(CultureInfo.InvariantCulture)})";
            case Array array: return $"array({array.Length.ToString(CultureInfo.InvariantCulture)})";
            case System.Collections.IDictionary dictionary:
                return $"dict({dictionary.Count.ToString(CultureInfo.InvariantCulture)})";
        }

        var type = value.GetType();
        // Generic-only IDictionary implementations do not always expose the
        // non-generic interface; their Count is still safe to report.
        if (type.GetInterfaces().Any(i => i.IsGenericType
                && i.GetGenericTypeDefinition() == typeof(IDictionary<,>))
            && type.GetProperty("Count")?.GetValue(value) is int genericCount)
        {
            return $"dict({genericCount.ToString(CultureInfo.InvariantCulture)})";
        }

        return Type.GetTypeCode(type) switch
        {
            TypeCode.SByte => "sbyte",
            TypeCode.Byte => "byte",
            TypeCode.Int16 => "short",
            TypeCode.UInt16 => "ushort",
            TypeCode.Int32 => "int",
            TypeCode.UInt32 => "uint",
            TypeCode.Int64 => "long",
            TypeCode.UInt64 => "ulong",
            TypeCode.Char => "char",
            TypeCode.Boolean => "bool",
            TypeCode.Single => "float",
            TypeCode.Double => "double",
            TypeCode.Decimal => "decimal",
            _ => "obj",
        };
    }

    private static bool DetectTestHost()
    {
        try
        {
            var processName = Process.GetCurrentProcess().ProcessName;
            if (processName.Contains("testhost", StringComparison.OrdinalIgnoreCase)
                || processName.Contains("vstest", StringComparison.OrdinalIgnoreCase)) return true;

            var entryName = Assembly.GetEntryAssembly()?.GetName().Name ?? "";
            if (entryName.Contains("testhost", StringComparison.OrdinalIgnoreCase)
                || entryName.Contains("vstest", StringComparison.OrdinalIgnoreCase)) return true;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var name = assembly.GetName().Name ?? "";
                if (name.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Microsoft.VisualStudio.TestPlatform", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (Exception)
        {
            // Detection is best-effort; diagnostics still must never break the caller.
        }
        return false;
    }

    private static void Write(string level, Type? source, string message)
    {
        // Every call site, including WriteWarn's interpolated paths, is sanitized here so
        // no absolute user path can reach app.log regardless of how a message was built.
        var prefix = source is null ? "" : $"{source.Name}: ";
        var line = $"[{DateTimeOffset.UtcNow:O}] [{level}] {prefix}{SanitizePaths(message)}";
        if (IsAttached) Debug.WriteLine(line);
        DiagnosticObserver?.Invoke(line);
        // Test runs deliberately exercise failure paths: keep LastError and the debugger
        // line, but never append exception text to the user's real application log.
        if (IsTestHost) return;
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
