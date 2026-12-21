using Microsoft.Win32;

namespace AlbionProfit.App.Services;

/// <summary>
/// Detects an installed Npcap without elevation or elevation requests. Npcap's
/// default installation is readable by non-admin users; only the "restrict to
/// admins" option breaks that. A game running elevated also needs an elevated
/// capture client.
/// </summary>
public static class NpcapDetector
{
    public const string OfficialPage = "https://npcap.com/#download";

    private static readonly string[] UninstallKeys =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Npcap",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Npcap"
    ];

    public static bool IsInstalled() => IsInstalled(Probe);

    /// <summary>Testable overload; the probe returns the DisplayName or null.</summary>
    public static bool IsInstalled(Func<string, string?> probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        return UninstallKeys.Select(probe).Any(name => !string.IsNullOrWhiteSpace(name));
    }

    public static string Describe() => Describe(Probe);

    /// <summary>Testable overload; the probe returns the DisplayName or null.</summary>
    public static string Describe(Func<string, string?> probe) => IsInstalled(probe)
        ? "Npcap detected. Capture works without admin."
        : $"Npcap not detected. Capture needs the official install once with admin rights: {OfficialPage}";

    private static string? Probe(string path)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key?.GetValue("DisplayName") as string;
        }
        catch (Exception)
        {
            return null; // registry access denied must never break startup
        }
    }
}
