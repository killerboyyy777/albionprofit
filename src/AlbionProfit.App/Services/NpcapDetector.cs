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

    // Npcap's official installer registers under "NpcapInst" in the 32-bit hive;
    // older releases used "Npcap" in either hive.
    private static readonly string[] UninstallKeys =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Npcap",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NpcapInst",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Npcap",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\NpcapInst"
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
        ? "Npcap detected. Capture works without admin (unless Npcap was installed with the 'restrict to admins' option)."
        : $"Npcap not detected. Setup downloads and installs the official Npcap automatically when needed with admin rights, or install it from {OfficialPage}";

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
