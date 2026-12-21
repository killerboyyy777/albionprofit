using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Source checks for the shared UI design system. The runtime layout is verified by hand
/// at 125% DPI; these tests keep the design tokens and contracts from drifting apart.
/// </summary>
public sealed class PerfUiStyleTests
{
    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found.");
            return dir.FullName;
        }
    }

    private static string Read(string relativePath) => File.ReadAllText(Path.Combine(RepoRoot, relativePath));

    private static readonly string[] Views =
    [
        "AlertCenterView", "BlackMarketView", "CraftingView", "CookingView", "DashboardView",
        "EnchantingView", "FlipperView", "GatheringView", "IslandView", "JournalView",
        "LaborersView", "LootLogView", "OptimizerView", "ProfileView", "SettingsView",
        "SniperView", "StorageHistoryView", "TradeMonitorView", "TransportView", "WatchlistView"
    ];

    [Fact]
    public void ControlsDefinesOneTypeScaleAndOneEmptyStateStyle()
    {
        var controls = Read("src/AlbionProfit.App/Styles/Controls.xaml");

        foreach (var (key, size) in new[]
                 {
                     ("CaptionTextStyle", "11"), ("BodyTextStyle", "12"), ("FormTextStyle", "13"),
                     ("SubheadTextStyle", "15"), ("TitleTextStyle", "24")
                 })
        {
            Assert.Contains($"x:Key=\"{key}\"", controls);
            Assert.Contains($"<Setter Property=\"FontSize\" Value=\"{size}\" />", controls);
        }

        Assert.Contains("x:Key=\"EmptyStateTextStyle\"", controls);
        Assert.Contains("BasedOn=\"{StaticResource SubheadTextStyle}\"", controls);
        Assert.Contains("<Setter Property=\"Foreground\" Value=\"{StaticResource SolidColorBrush.Text.4}\" />", controls);
        Assert.Contains("x:Key=\"NumericCellStyle\"", controls);
        Assert.Contains("<Setter Property=\"TextAlignment\" Value=\"Right\" />", controls);

        var sizes = System.Text.RegularExpressions.Regex
            .Matches(controls, @"<Setter Property=""FontSize"" Value=""(\d+)""")
            .Select(match => match.Groups[1].Value)
            .Distinct()
            .OrderBy(value => value)
            .ToArray();
        Assert.Equal(new[] { "11", "12", "13", "15", "24" }, sizes);
    }

    [Fact]
    public void FocusAndOutlineTokensAreShared()
    {
        var controls = Read("src/AlbionProfit.App/Styles/Controls.xaml");
        var shell = Read("src/AlbionProfit.App/Styles/ShellStyles.xaml");

        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(
            controls, @"Trigger Property=""IsKeyboardFocusWithin"" Value=""True""").Count);
        Assert.Contains("x:Key=\"AlertsBadgeStyle\"", controls);
        Assert.Contains("<DataTrigger Binding=\"{Binding AlertCount}\" Value=\"0\">", controls);
        Assert.Contains("GridLinesVisibility\" Value=\"None\"", controls);
        Assert.DoesNotContain("HorizontalGridLinesBrush", controls);
        Assert.DoesNotContain("Webdings", shell);
        Assert.DoesNotContain("BorderBrush=\"{StaticResource SolidColorBrush.Text.6}\"", controls);
        Assert.DoesNotContain("BorderBrush=\"{StaticResource SolidColorBrush.Text.7}\"", controls);
    }

    [Fact]
    public void ShellUsesOneMdl2IconFamily()
    {
        var code = Read("src/AlbionProfit.App/Views/MainWindow.xaml.cs");
        var nav = Read("src/AlbionProfit.App/Styles/TabControlStyles.xaml");
        var shell = Read("src/AlbionProfit.App/Styles/ShellStyles.xaml");
        var window = Read("src/AlbionProfit.App/Views/MainWindow.xaml");

        Assert.Contains("Segoe MDL2 Assets", code);
        Assert.Contains("ModuleGlyphs", code);
        var glyphs = System.Text.RegularExpressions.Regex
            .Matches(code, @"\[""[^""]+""\] = ""\\u([A-F0-9]{4})""")
            .Select(match => match.Groups[1].Value)
            .ToArray();
        Assert.Equal(21, glyphs.Length);
        Assert.Equal(21, glyphs.Distinct().Count());
        Assert.Contains("Segoe MDL2 Assets", nav);
        Assert.DoesNotContain("Segoe UI Symbol", nav);
        Assert.Contains("Segoe MDL2 Assets", shell);
        Assert.Contains("&#xE922;", shell);
        Assert.Contains("&#xE923;", shell);
        Assert.Contains("&#xE921;", window);
        Assert.Contains("&#xE8BB;", window);
        Assert.DoesNotContain("ToolTip=\"{Binding Text, RelativeSource={RelativeSource Self}}\"", window);
        Assert.DoesNotContain("Visibility=\"Collapsed\"", Read("src/AlbionProfit.App/Views/MainWindow.xaml")
            .Split("Wallet: ")[1]);
    }

    [Fact]
    public void EveryModuleViewHasASentenceCaseTitleAndDescriptor()
    {
        foreach (var view in Views)
        {
            var xaml = Read($"src/AlbionProfit.App/Views/{view}.xaml");
            Assert.Contains("ModuleTitleStyle", xaml);
            Assert.Contains("ModuleDescriptionStyle", xaml);
            // The rule is about visible titles and descriptors, not comments that
            // document the exact basis labels (which legitimately contain " - ").
            var visible = System.Text.RegularExpressions.Regex.Replace(
                xaml, "<!--.*?-->", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.DoesNotContain(" - ", visible);
        }

        var flipper = Read("src/AlbionProfit.App/Views/FlipperView.xaml");
        Assert.Contains("ModuleTitleStyle}\" Text=\"Flipper\"", flipper);
        var dashboard = Read("src/AlbionProfit.App/Views/DashboardView.xaml");
        Assert.Contains("ModuleTitleStyle}\" Text=\"Dashboard\"", dashboard);
        Assert.DoesNotContain("Dashboard \u2014", dashboard);
        var trades = Read("src/AlbionProfit.App/Views/TradeMonitorView.xaml");
        Assert.Contains("ModuleTitleStyle}\" Text=\"Trades\"", trades);
        var storage = Read("src/AlbionProfit.App/Views/StorageHistoryView.xaml");
        Assert.Contains("ModuleTitleStyle}\" Text=\"Storage\"", storage);
        var loot = Read("src/AlbionProfit.App/Views/LootLogView.xaml");
        Assert.Contains("ModuleTitleStyle}\" Text=\"Loot\"", loot);
    }

    [Fact]
    public void NumericColumnsAndEmptyStatesUseSharedStylesEverywhere()
    {
        var totalNumericColumns = 0;
        foreach (var view in Views)
        {
            var xaml = Read($"src/AlbionProfit.App/Views/{view}.xaml");
            var numeric = System.Text.RegularExpressions.Regex.Matches(
                xaml, @"StringFormat=(?:N0|N2|F1|F2|F3|P0)|\Binding (?:Count|Quantity|Level|Tier|Quality)\}");
            Assert.True(numeric.Count == 0 || xaml.Contains("NumericCellStyle"));
            totalNumericColumns += System.Text.RegularExpressions.Regex.Matches(xaml, "NumericCellStyle").Count;
            Assert.DoesNotContain("GridLinesVisibility=\"Horizontal\"", xaml);
            Assert.DoesNotContain("HorizontalGridLinesBrush", xaml);
            Assert.DoesNotContain("SolidColorBrush.Text.6\"", xaml);
        }
        Assert.True(totalNumericColumns >= 40);

        string[] withEmptyState =
        [
            "AlertCenterView", "BlackMarketView", "CraftingView", "DashboardView", "EnchantingView",
            "FlipperView", "GatheringView", "IslandView", "JournalView", "LaborersView", "LootLogView",
            "OptimizerView", "ProfileView", "SniperView", "StorageHistoryView", "TradeMonitorView",
            "TransportView", "WatchlistView"
        ];
        foreach (var view in withEmptyState)
            Assert.Contains("EmptyStateTextStyle", Read($"src/AlbionProfit.App/Views/{view}.xaml"));
    }

    [Fact]
    public void SettingsAndLegacyControlsAreTidied()
    {
        var settings = Read("src/AlbionProfit.App/Views/SettingsView.xaml");
        Assert.Contains("SectionHeadingStyle", settings);
        Assert.Contains("Content=\"Scan every (s)\"", settings);
        var flippers = Read("src/AlbionProfit.App/Views/FlipperView.xaml");
        Assert.Contains("Content=\"Mark taken\" Style=\"{StaticResource PrimaryButtonStyle}\"", flippers);
        var laborers = Read("src/AlbionProfit.App/Views/LaborersView.xaml");
        Assert.DoesNotContain("Upkeep", laborers);
        var vm = Read("src/AlbionProfit.App/ViewModels/MainWindowViewModel.cs");
        Assert.Contains("_serverStatusText = \"Europe\"", vm);
        Assert.DoesNotContain("\"europe\"", vm);
    }
}
