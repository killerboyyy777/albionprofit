using AlbionProfit.App.Common;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Keeps the shared dark shell and its UI contracts from regressing.</summary>
public sealed class UiInvariantTests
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

    [Fact]
    public void ControlsAreMergedAfterColors()
    {
        var app = Read("src/AlbionProfit.App/App.xaml");
        Assert.True(app.IndexOf("Styles/Controls.xaml", StringComparison.Ordinal)
                    > app.IndexOf("Styles/Colors.xaml", StringComparison.Ordinal));
        Assert.True(app.IndexOf("Styles/Controls.xaml", StringComparison.Ordinal)
                    > app.IndexOf("Styles/Converters.xaml", StringComparison.Ordinal));
    }

    [Fact]
    public void SharedControlsDefineTheFullDarkSet()
    {
        var controls = Read("src/AlbionProfit.App/Styles/Controls.xaml");
        foreach (var key in new[]
        {
            "PrimaryButtonStyle", "SecondaryButtonStyle", "DangerButtonStyle", "GhostButtonStyle",
            "ToggleButtonBaseStyle", "DataGridColumnHeaderStyle", "ErrorTextStyle"
        })
            Assert.Contains($"x:Key=\"{key}\"", controls);
        foreach (var type in new[] { "TextBox", "ComboBox", "CheckBox", "ScrollBar", "DataGrid", "ToolTip" })
            Assert.Contains($"TargetType=\"{{x:Type {type}}}\"", controls);
    }

    [Fact]
    public void MarketViewsUseTheSharedHeaderStyle()
    {
        foreach (var view in new[] { "FlipperView.xaml", "BlackMarketView.xaml", "SniperView.xaml" })
        {
            var xaml = Read($"src/AlbionProfit.App/Views/{view}");
            Assert.DoesNotContain("<Style TargetType=\"DataGridColumnHeader\"", xaml);
            Assert.DoesNotContain("Background.7", xaml);
        }
    }

    [Fact]
    public void HeaderUsesHumanFallbacksAndStableAutomationNames()
    {
        var xaml = Read("src/AlbionProfit.App/Views/MainWindow.xaml");
        Assert.DoesNotContain("NO_CHARACTER", xaml);
        Assert.DoesNotContain("CAPTURE__OFFLINE", xaml);
        Assert.DoesNotContain("ALBION PROFIT", xaml);
        Assert.DoesNotContain("LocationStatusText", xaml); // the dead location row is gone
        Assert.Contains("AutomationProperties.Name=\"{Binding AlertCount, StringFormat=", xaml);
        Assert.Contains("AutomationProperties.Name=\"{Binding Text, RelativeSource={RelativeSource Self}}\"", xaml);
    }

    [Fact]
    public void WindowButtonsHaveCloseAndMaximizeStyles()
    {
        var styles = Read("src/AlbionProfit.App/Styles/ShellStyles.xaml");
        Assert.Contains("x:Key=\"CloseButtonStyle\"", styles);
        Assert.Contains("x:Key=\"MaximizeButtonStyle\"", styles);
        Assert.Contains("Accent.Red.4", styles);
        Assert.DoesNotContain("x:Key=\"PrimaryButtonStyle\"", styles);
    }

    [Fact]
    public void CommandFaultsAreReportedToTheOwner()
    {
        string? message = null;
        var command = new RelayCommand(
            () => throw new InvalidOperationException("bad path"),
            ex => message = ex.Message);
        command.Execute(null);
        Assert.Equal("bad path", message);
    }
}
