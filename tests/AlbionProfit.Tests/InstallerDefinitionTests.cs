using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Installer scripts cannot be executed by xUnit, but their wiring is a contract:
/// per-user scope, HKCU registration, optional shortcuts, and Npcap never bundled.
/// </summary>
public sealed class InstallerDefinitionTests
{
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

    private static string Read(string relativePath) => File.ReadAllText(Path.Combine(RepoRoot, relativePath));

    private static string Product => Read("installer/Product.wxs");

    private static string NpcapHelper => Read("installer/Install-Npcap.ps1");

    [Fact]
    public void MsiIsPerUserAndNeverSetsAllUsers()
    {
        Assert.Contains("Scope=\"perUser\"", Product);
        Assert.DoesNotContain("ALLUSERS", Product, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PerUserAppsAndFeaturesEntryHasTheFullContract()
    {
        Assert.Contains(@"Root=""HKCU"" Key=""Software\Microsoft\Windows\CurrentVersion\Uninstall\[ProductCode]""", Product);
        foreach (var value in new[]
        {
            "DisplayName", "DisplayVersion", "Publisher", "DisplayIcon", "EstimatedSize",
            "InstallLocation", "UninstallString", "QuietUninstallString"
        })
            Assert.Contains($"Name=\"{value}\"", Product);
        Assert.Contains("MsiExec.exe /X[ProductCode] /qn", Product);
    }

    [Fact]
    public void LoginStartupUsesHkcuRunWithMinimizedSwitch()
    {
        Assert.Contains(@"Software\Microsoft\Windows\CurrentVersion\Run", Product);
        Assert.Contains("--minimized", Product);
        Assert.DoesNotContain("Root=\"HKLM\"", Product);
    }

    [Fact]
    public void DesktopShortcutAndLoginStartupAreOptional()
    {
        Assert.Contains("INSTALLDESKTOP_SHORTCUT=1", Product);
        Assert.Contains("RUNATLOGIN=1", Product);
        Assert.Contains("INSTALLDESKTOP_SHORTCUT=$desktop", Read("installer/Install-AlbionProfit.ps1"));
    }

    [Fact]
    public void UserDataIsNotInstalledOrRemovedByTheMsi()
    {
        Assert.DoesNotContain(".db\"", Product);
        Assert.DoesNotContain("Directory Id=\"Store", Product);
        Assert.Contains("survive upgrades/uninstall", Product);
    }

    [Fact]
    public void NpcapIsNeverBundled()
    {
        Assert.Empty(Directory.GetFiles(InstallerDir, "*.exe", SearchOption.TopDirectoryOnly));
        Assert.Contains("https://npcap.com/#download", NpcapHelper);
        Assert.Contains("Get-AuthenticodeSignature", NpcapHelper);
        Assert.Contains("already installed", NpcapHelper);
    }

    [Fact]
    public void PortableZipAndMsiAreBothProduced()
    {
        var build = Read("installer/build-installer.ps1");
        Assert.Contains("AlbionProfitSetup.msi", build);
        Assert.Contains("AlbionProfit-win-x64.zip", build);
        Assert.Contains("Compress-Archive", build);
    }
}
