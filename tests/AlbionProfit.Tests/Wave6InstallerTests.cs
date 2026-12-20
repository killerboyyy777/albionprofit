using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Source assertions for the Wave 6 installer findings: optional choices survive an
/// upgrade, the first-run seed ships in the MSI, and -NonInteractive never opens a browser.
/// </summary>
public sealed class Wave6InstallerTests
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

    private static string Read(string relativePath) => File.ReadAllText(Path.Combine(RepoRoot, relativePath));

    private static string Product => Read("installer/Product.wxs");

    private static string NpcapHelper => Read("installer/Install-Npcap.ps1");

    private static string ElementBlock(string source, string openTag, string closeTag)
    {
        var start = source.IndexOf(openTag, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing element: {openTag}");
        var end = source.IndexOf(closeTag, start + openTag.Length, StringComparison.Ordinal);
        Assert.True(end >= 0, $"Unclosed element: {openTag}");
        return source[start..(end + closeTag.Length)];
    }

    private static string PropertyBlock(string id) =>
        ElementBlock(Product, $"<Property Id=\"{id}\"", "</Property>");

    private static string ComponentBlock(string id) =>
        ElementBlock(Product, $"<Component Id=\"{id}\"", "</Component>");

    private static int Count(string source, string text)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(text, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += text.Length;
        }
        return count;
    }

    // --- Finding 10: optional choices survive MajorUpgrade -------------------------------

    [Fact]
    public void DesktopShortcutChoiceIsReloadedAndPersisted()
    {
        var property = PropertyBlock("INSTALLDESKTOP_SHORTCUT");
        Assert.Contains("<RegistrySearch", property);
        Assert.Contains(@"Root=""HKCU""", property);
        Assert.Contains(@"Key=""Software\AlbionProfit\Setup""", property);
        Assert.Contains("Name=\"DesktopShortcut\"", property);
        Assert.Contains("Type=\"raw\"", property);
        Assert.Contains("Secure=\"yes\"", property);

        var component = ComponentBlock("DesktopShortcut");
        Assert.Contains("Condition=\"INSTALLDESKTOP_SHORTCUT=1\"", component);
        Assert.Contains(@"Key=""Software\AlbionProfit\Setup"" Name=""DesktopShortcut""", component);
        Assert.Contains("KeyPath=\"yes\"", component);
    }

    [Fact]
    public void RunAtLoginChoiceIsReloadedAndPersisted()
    {
        var property = PropertyBlock("RUNATLOGIN");
        Assert.Contains("<RegistrySearch", property);
        Assert.Contains(@"Root=""HKCU""", property);
        Assert.Contains(@"Key=""Software\AlbionProfit\Setup""", property);
        Assert.Contains("Name=\"RunAtLogin\"", property);
        Assert.Contains("Type=\"raw\"", property);
        Assert.Contains("Secure=\"yes\"", property);

        var component = ComponentBlock("RunAtLogin");
        Assert.Contains("Condition=\"RUNATLOGIN=1\"", component);
        Assert.Contains(@"Software\Microsoft\Windows\CurrentVersion\Run", component);
        Assert.Contains("--minimized", component);
        Assert.Contains(@"Key=""Software\AlbionProfit\Setup"" Name=""RunAtLogin""", component);
    }

    [Fact]
    public void SavedChoiceKeysMatchBetweenSearchAndWritingComponents()
    {
        foreach (var (propertyId, componentId, name) in new[]
        {
            ("INSTALLDESKTOP_SHORTCUT", "DesktopShortcut", "DesktopShortcut"),
            ("RUNATLOGIN", "RunAtLogin", "RunAtLogin")
        })
        {
            var searched = PropertyBlock(propertyId);
            var written = ComponentBlock(componentId);
            Assert.Contains(@"Root=""HKCU""", searched);
            Assert.Contains(@"Root=""HKCU""", written);
            Assert.Contains(@"Key=""Software\AlbionProfit\Setup""", searched);
            Assert.Contains(@"Key=""Software\AlbionProfit\Setup""", written);
            Assert.Contains($"Name=\"{name}\"", searched);
            Assert.Contains($"Name=\"{name}\"", written);
        }
    }

    [Fact]
    public void OptionalChoicesStillDefaultOffForFreshInstalls()
    {
        var product = Product;
        Assert.Contains(@"<Property Id=""INSTALLDESKTOP_SHORTCUT"" Value=""0"" Secure=""yes"">", product);
        Assert.Contains(@"<Property Id=""RUNATLOGIN"" Value=""0"" Secure=""yes"">", product);
        Assert.Contains("<MajorUpgrade", product);
    }

    // --- Finding 11: bootstrap seed file ships in the MSI -------------------------------

    [Fact]
    public void MsiInstallsBootstrapSeedFileFromTheDataSeedsFolder()
    {
        var product = Product;
        Assert.Contains(@"<Directory Id=""INSTALLFOLDER"" Name=""AlbionProfit"">", product);
        Assert.Contains(@"<Directory Id=""DataFolder"" Name=""data"">", product);
        Assert.Contains(@"<Directory Id=""SeedsFolder"" Name=""seeds"">", product);
        Assert.Contains(@"Source=""..\data\seeds\bootstrap-items.json""", product);

        var component = ComponentBlock("BootstrapSeeds");
        Assert.DoesNotContain("Condition=", component);
        Assert.Contains(@"Key=""Software\AlbionProfit\Setup\Files""", component);
        Assert.Contains("KeyPath=\"yes\"", component);
        Assert.Contains(@"<File Id=""BootstrapItemsFile"" Source=""..\data\seeds\bootstrap-items.json"" KeyPath=""no"" />", component);
        Assert.Contains(@"<ComponentRef Id=""BootstrapSeeds"" />", product);
    }

    [Fact]
    public void SeedPathMatchesWhatFirstRunServiceReads()
    {
        var firstRun = Read("src/AlbionProfit.App/Services/FirstRunService.cs");
        var appProject = Read("src/AlbionProfit.App/AlbionProfit.App.csproj");

        Assert.Contains("Path.Combine(dataDirectory, \"seeds\", \"bootstrap-items.json\")", firstRun);
        Assert.Contains(@"Link=""data\seeds\bootstrap-items.json""", appProject);
        Assert.Contains(@"Source=""..\data\seeds\bootstrap-items.json""", Product);
    }

    // --- Finding 12: non-interactive Npcap does not open a browser ----------------------

    [Fact]
    public void NonInteractiveNpcapOnlyPrintsTheOfficialUrl()
    {
        var script = NpcapHelper;
        var start = script.IndexOf("if ($NonInteractive -or $OpenPageOnly)", StringComparison.Ordinal);
        Assert.True(start >= 0, "Non-interactive branch is missing.");
        var end = script.IndexOf("if ($OpenPageOnly)", start, StringComparison.Ordinal);
        Assert.True(end >= 0, "Non-interactive branch has no OpenPageOnly guard.");
        var branch = script[start..end];

        Assert.Contains("Write-Host", branch);
        Assert.Contains("$officialPage", branch);
        Assert.DoesNotContain("Start-Process", branch);
        Assert.Contains("exit 0", script[end..]);
    }

    [Fact]
    public void OnlyOpenPageOnlyOpensTheBrowser()
    {
        var script = NpcapHelper;
        Assert.Equal(1, Count(script, "Start-Process $officialPage"));

        var guard = ElementBlock(script, "if ($OpenPageOnly)", "}");
        Assert.Contains("Start-Process $officialPage", guard);
    }

    [Fact]
    public void InteractiveConsentDownloadAndSignatureCheckRemain()
    {
        var script = NpcapHelper;
        Assert.Contains("Read-Host", script);
        Assert.Contains("Invoke-WebRequest -Uri 'https://npcap.com/' -UseBasicParsing", script);
        Assert.Contains("Get-AuthenticodeSignature", script);
        Assert.Contains("SignerCertificate.Subject -notmatch 'Nmap|Insecure'", script);
        Assert.Contains("Start-Process -FilePath $target -Verb RunAs -Wait", script);
    }

    [Fact]
    public void SilentInstallerPassesNonInteractiveToNpcapHelper()
    {
        Assert.Contains("-NonInteractive:$Silent", Read("installer/Install-AlbionProfit.ps1"));
    }
}
