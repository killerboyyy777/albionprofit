using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Wave 7 finding 4: a raw RegistrySearch of a REG_DWORD marker yields "#1", not "1",
/// so the optional-choice component conditions (...=1) never match on upgrade and the
/// desktop shortcut / HKCU Run entry are lost. These tests assert the ACTUAL chain:
/// search -> AppSearch normalization -> component condition -> DWORD marker -> next search.
/// Also covers finding 10: the seed and dataset-hash files remain in the MSI.
/// </summary>
public sealed class Wave7InstallerTests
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

    // property id, RegistrySearch id, component id, saved marker name
    private static readonly (string Property, string SearchId, string Component, string Marker)[] Choices =
    {
        ("INSTALLDESKTOP_SHORTCUT", "SavedDesktopShortcut", "DesktopShortcut", "DesktopShortcut"),
        ("RUNATLOGIN", "SavedRunAtLogin", "RunAtLogin", "RunAtLogin"),
    };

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

    private static string SetPropertyBlock(string id)
    {
        var openTag = $"<SetProperty Id=\"{id}\"";
        var start = Product.IndexOf(openTag, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing SetProperty: {id}");
        var end = Product.IndexOf("/>", start, StringComparison.Ordinal);
        Assert.True(end >= 0, $"Unclosed SetProperty: {id}");
        return Product[start..(end + 2)];
    }

    // --- Step 1: the search reads the saved DWORD marker -------------------------------

    [Fact]
    public void RawSearchReadsTheSavedMarkerForEachChoice()
    {
        foreach (var (property, searchId, _, marker) in Choices)
        {
            var p = PropertyBlock(property);
            Assert.Contains(@"Value=""0"" Secure=""yes""", p);
            Assert.Contains($@"<RegistrySearch Id=""{searchId}"" Root=""HKCU""", p);
            Assert.Contains(@"Key=""Software\AlbionProfit\Setup""", p);
            Assert.Contains($@"Name=""{marker}""", p);
            Assert.Contains(@"Type=""raw""", p);
        }
    }

    // --- Step 2: the "#1" raw-DWORD value is normalized immediately after AppSearch ----

    [Fact]
    public void SetPropertyNormalizesDwordRawMarkerAfterAppSearch()
    {
        foreach (var (property, _, _, _) in Choices)
        {
            var set = SetPropertyBlock(property);
            Assert.Contains(@"Value=""1""", set);
            Assert.Contains(@"After=""AppSearch""", set);
            Assert.Contains(
                $@"Condition=""{property}=&quot;#1&quot; OR {property}=&quot;1&quot;""",
                set);
        }
    }

    // --- Step 3: the components gate on the normalized property -------------------------

    [Fact]
    public void ComponentConditionsUseTheNormalizedProperties()
    {
        Assert.Contains(@"Condition=""INSTALLDESKTOP_SHORTCUT=1""", ComponentBlock("DesktopShortcut"));
        Assert.Contains(@"Condition=""RUNATLOGIN=1""", ComponentBlock("RunAtLogin"));
    }

    // --- Step 4: the components write the DWORD marker the search reads back -----------

    [Fact]
    public void ComponentsWriteTheDwordMarkerTheSearchReadsBack()
    {
        foreach (var (property, _, component, marker) in Choices)
        {
            var c = ComponentBlock(component);
            Assert.Contains(@"Root=""HKCU""", c);
            Assert.Contains(@"Key=""Software\AlbionProfit\Setup""", c);
            Assert.Contains($@"Name=""{marker}""", c);
            Assert.Contains(@"Type=""integer""", c);
            Assert.Contains(@"Value=""1""", c);

            // The search targets exactly the key/name/value the component writes.
            var p = PropertyBlock(property);
            Assert.Contains(@"Root=""HKCU""", p);
            Assert.Contains(@"Key=""Software\AlbionProfit\Setup""", p);
            Assert.Contains($@"Name=""{marker}""", p);
            Assert.Contains(@"Type=""raw""", p);
        }
    }

    // --- The four steps must be wired to the same property + marker ---------------------

    [Fact]
    public void SearchNormalizationConditionAndMarkerFormOneChain()
    {
        foreach (var (property, searchId, component, marker) in Choices)
        {
            var p = PropertyBlock(property);
            var set = SetPropertyBlock(property);
            var c = ComponentBlock(component);

            // search reads 'property' from marker 'marker'
            Assert.Contains($@"<RegistrySearch Id=""{searchId}""", p);
            Assert.Contains($@"Name=""{marker}""", p);

            // normalization targets the same property and handles the raw DWORD "#1"
            Assert.Contains($@"<SetProperty Id=""{property}""", set);
            Assert.Contains(@"After=""AppSearch""", set);
            Assert.Contains("&quot;#1&quot;", set);

            // component condition tests the normalized property
            Assert.Contains($@"Condition=""{property}=1""", c);

            // component writes the same marker back as a DWORD 1
            Assert.Contains($@"Name=""{marker}""", c);
            Assert.Contains(@"Type=""integer""", c);
            Assert.Contains(@"Value=""1""", c);
        }
    }

    // --- Invariants that must survive the fix -------------------------------------------

    [Fact]
    public void FreshInstallsStayPerUserWithChoicesOffAndSameVersionUpgrades()
    {
        var product = Product;
        Assert.Contains(@"Scope=""perUser""", product);
        Assert.DoesNotContain("ALLUSERS", product, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"<MajorUpgrade AllowSameVersionUpgrades=""yes""", product);

        foreach (var (property, _, _, _) in Choices)
            Assert.Contains($@"<Property Id=""{property}"" Value=""0"" Secure=""yes"">", PropertyBlock(property));
    }

    // --- Finding 10: seed and dataset hashes still ship in the MSI -----------------------

    [Fact]
    public void MsiStillInstallsSeedAndDatasetHashFiles()
    {
        var product = Product;

        var boot = ComponentBlock("BootstrapSeeds");
        Assert.DoesNotContain("Condition=", boot);
        Assert.Contains(@"Source=""..\data\seeds\bootstrap-items.json""", boot);
        Assert.Contains(@"<ComponentRef Id=""BootstrapSeeds"" />", product);

        var hashes = ComponentBlock("DatasetHashes");
        Assert.Contains(@"<File Id=""DatasetHashFile"" Source=""..\data\datasets.sha256"" KeyPath=""no"" />", hashes);
        // DatasetHashes lives in AppFiles, which the Main feature pulls in.
        Assert.Contains(@"<Component Id=""DatasetHashes""", product);
        Assert.Contains(@"<ComponentGroupRef Id=""AppFiles"" />", product);

        Assert.True(File.Exists(Path.Combine(RepoRoot, "data/seeds/bootstrap-items.json")));
        Assert.True(File.Exists(Path.Combine(RepoRoot, "data/datasets.sha256")));
    }
}
