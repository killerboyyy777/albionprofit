using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Contract tests for automatic Npcap setup. Every test runs without network access,
/// elevation or an installed Npcap driver: WiX/PowerShell source assertions plus
/// Install-Npcap.ps1 -SelfTest on Windows.
///
/// Manual clean-VM check (needs a fresh Windows VM and network access):
/// 1. Run AlbionProfitSetup.msi on a VM with no Npcap installed (or use
///    Install-AlbionProfit.ps1 to set the optional shortcuts first).
/// 2. Accept Npcap's single UAC prompt during setup, or decline it and confirm the
///    MSI still completes and Settings shows the missing capture backend diagnostic
///    with the official download link.
/// 3. Launch AlbionProfit and Albion Online, then verify header character detection
///    picks up the logged-in character while capture is active.
/// </summary>
public sealed class NpcapInstallerTests
{
    private const string PinnedUrl = "https://npcap.com/dist/npcap-1.90.exe";

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found from " + AppContext.BaseDirectory);
            return dir.FullName;
        }
    }

    private static string InstallerDir => Path.Combine(RepoRoot, "installer");

    private static string Product => File.ReadAllText(Path.Combine(InstallerDir, "Product.wxs"));

    private static string NpcapHelper => File.ReadAllText(Path.Combine(InstallerDir, "Install-Npcap.ps1"));

    private static string ElementBlock(string source, string openTag, string closeTag)
    {
        var start = source.IndexOf(openTag, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing element: {openTag}");
        var end = source.IndexOf(closeTag, start + openTag.Length, StringComparison.Ordinal);
        Assert.True(end >= 0, $"Unclosed element: {openTag}");
        return source[start..(end + closeTag.Length)];
    }

    [Fact]
    public void MsiNeverBundlesAnNpcapInstallerBinary()
    {
        var product = Product;
        Assert.False(Regex.IsMatch(product, @"<File\b[^>]*npcap-[^""]*\.exe", RegexOptions.IgnoreCase),
            "Product.wxs must not bundle an Npcap installer binary.");
        Assert.Empty(Directory.GetFiles(InstallerDir, "npcap-*.exe", SearchOption.TopDirectoryOnly));
        Assert.Contains("Npcap is never bundled", product);
    }

    [Fact]
    public void DeferredCustomActionRunsAutomaticNpcapSetupAfterInstallFiles()
    {
        var product = Product;
        var action = ElementBlock(product, "<CustomAction Id=\"InstallNpcapOnDemand\"", "/>");
        var sequence = ElementBlock(product, "<Custom Action=\"InstallNpcapOnDemand\"", "/>");

        Assert.Contains("Execute=\"deferred\"", action);
        Assert.Contains("Impersonate=\"yes\"", action);
        Assert.Contains("Return=\"ignore\"", action);
        Assert.Contains("Install-Npcap.ps1", action);
        Assert.Contains("-Auto", action);
        Assert.DoesNotContain("-Verb RunAs", action);

        Assert.Contains("After=\"InstallFiles\"", sequence);
        Assert.Contains("NOT REMOVE=", sequence);
    }

    [Fact]
    public void PerUserScopeAndHkcuArpEntryAreRetained()
    {
        var product = Product;
        Assert.Contains("Scope=\"perUser\"", product);
        Assert.DoesNotContain("ALLUSERS", product, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"Root=""HKCU"" Key=""Software\Microsoft\Windows\CurrentVersion\Uninstall\[ProductCode]""", product);
        Assert.Contains("Name=\"QuietUninstallString\"", product);
        Assert.Contains(@"Software\Microsoft\Windows\CurrentVersion\Run", product);
    }

    [Fact]
    public void NpcapHelperPinsTheOfficialInstallerAndIncludesNpcapInstKey()
    {
        var helper = NpcapHelper;
        Assert.Contains("'" + PinnedUrl + "'", helper);
        Assert.Contains(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Npcap", helper);
        Assert.Contains(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NpcapInst", helper);
        Assert.Contains(@"HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\NpcapInst", helper);
    }

    [Fact]
    public void NpcapHelperVerifiesAuthenticodeBeforeLaunching()
    {
        var helper = NpcapHelper;
        var signatureCheck = helper.IndexOf("if (-not (Test-NpcapSignature -Path $Target))", StringComparison.Ordinal);
        var launch = helper.IndexOf("Start-Process -FilePath $Target", StringComparison.Ordinal);
        Assert.True(signatureCheck >= 0, "Missing signature rejection before launch.");
        Assert.True(launch > signatureCheck, "Signature check must happen before the installer launches.");
        Assert.Contains("Get-AuthenticodeSignature", helper);
    }

    [Fact]
    public void NpcapHelperExposesAutoAndSelfTestSwitches()
    {
        var helper = NpcapHelper;
        Assert.Contains("[switch] $Auto", helper);
        Assert.Contains("[switch] $SelfTest", helper);
        Assert.Contains("if ($Auto)", helper);
        Assert.Contains("if ($SelfTest)", helper);
    }

    [Fact]
    public void SelfTestReportsPinnedContractWithoutNetworkOrNpcap()
    {
        if (!OperatingSystem.IsWindows()) return;

        var powershell = FindWindowsPowerShell();
        if (powershell is null) return;

        var script = Path.Combine(InstallerDir, "Install-Npcap.ps1");
        var startInfo = new ProcessStartInfo
        {
            FileName = powershell,
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -SelfTest",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        // Windows PowerShell 5.1 cannot autoload Microsoft.PowerShell.Security when it
        // inherits a PowerShell 7 module path from the test host.
        startInfo.Environment["PSModulePath"] =
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules") + ";" +
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsPowerShell", "Modules");

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start powershell.exe.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("Install-Npcap.ps1 -SelfTest timed out.");
        }

        Assert.True(process.ExitCode == 0, $"SelfTest failed (exit {process.ExitCode}): {stderr} {stdout}");

        using var document = JsonDocument.Parse(stdout.Trim());
        var root = document.RootElement;
        Assert.Equal(PinnedUrl, GetProperty(root, "url").GetString());

        var keys = GetProperty(root, "keys");
        Assert.Equal(JsonValueKind.Array, keys.ValueKind);
        Assert.Equal(4, keys.GetArrayLength());
        var keyList = keys.EnumerateArray().Select(k => k.GetString() ?? string.Empty).ToArray();
        Assert.Contains(keyList, k => k.EndsWith(@"\Uninstall\NpcapInst", StringComparison.OrdinalIgnoreCase));

        var silentArgs = GetProperty(root, "silentArgs");
        if (silentArgs.ValueKind == JsonValueKind.Array)
            Assert.Equal(0, silentArgs.GetArrayLength());
        else if (silentArgs.ValueKind == JsonValueKind.String)
            Assert.Equal(string.Empty, silentArgs.GetString());
        else
            Assert.Fail("silentArgs must be an empty array or empty string.");

        Assert.True(GetProperty(root, "signatureRejectsUnsigned").GetBoolean());
        Assert.True(GetProperty(root, "signatureRejectsMissing").GetBoolean());
    }

    private static JsonElement GetProperty(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        throw new Xunit.Sdk.XunitException($"SelfTest JSON is missing '{name}': {root}");
    }

    private static string? FindWindowsPowerShell()
    {
        var systemPath = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (File.Exists(systemPath)) return systemPath;

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var folder in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(folder, "powershell.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
