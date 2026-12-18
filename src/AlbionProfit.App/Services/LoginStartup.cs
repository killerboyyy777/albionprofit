using System.Diagnostics;
using Microsoft.Win32;

namespace AlbionProfit.App.Services;

/// <summary>HKCU Run-key login startup; never writes machine-wide keys or needs admin.</summary>
public interface ILoginStartup
{
    bool IsEnabled { get; }

    void Enable(string arguments);

    void Disable();
}

public sealed class RegistryLoginStartup : ILoginStartup
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AlbionProfit";
    private readonly string _executable;

    public RegistryLoginStartup(string? executable = null)
    {
        // A stale or synthetic path must never be written into the Run key.
        _executable = ValidateExecutable(executable ?? Environment.ProcessPath) ?? "";
    }

    /// <summary>Returns a trimmed, existing .exe path, or null when it is unusable.</summary>
    public static string? ValidateExecutable(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable)) return null;
        var path = executable.Trim().Trim('"');
        if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)) return null;
        return File.Exists(path) ? path : null;
    }

    public bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
                return key?.GetValue(ValueName) is string;
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"Login startup query failed: {exception}");
                return false;
            }
        }
    }

    public void Enable(string arguments)
    {
        if (_executable.Length == 0) return;
        arguments ??= "";
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            key.SetValue(ValueName, $"\"{_executable}\" {arguments}".Trim());
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Login startup enable failed: {exception}");
        }
    }

    public void Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, true);
            key?.DeleteValue(ValueName, false);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Login startup disable failed: {exception}");
        }
    }
}
