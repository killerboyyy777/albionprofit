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

    public RegistryLoginStartup(string? executable = null) =>
        _executable = executable ?? Environment.ProcessPath ?? "AlbionProfit.exe";

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue(ValueName) is string;
        }
    }

    public void Enable(string arguments)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        key.SetValue(ValueName, $"\"{_executable}\" {arguments}".Trim());
    }

    public void Disable()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, true);
        key?.DeleteValue(ValueName, false);
    }
}
