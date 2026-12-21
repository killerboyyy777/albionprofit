using System.Text.RegularExpressions;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Accessibility findings 3-5. The suite uses deterministic source assertions over the XAML:
/// constructing a WPF Application inside the test process leaves process-wide state that can
/// deadlock unrelated tests, so the real UIA dump is performed by the harness against the
/// running app instead of here.
/// </summary>
public sealed class AlertsAccessibilityTests
{
    private static readonly string[] InteractiveTypes = { "TextBox", "ComboBox", "DataGrid", "CheckBox", "Button" };

    private static readonly Regex InteractiveElement = new(
        "<(" + string.Join("|", InteractiveTypes) + @")(?=[\s/>])([^>]*?)/?>",
        RegexOptions.Singleline | RegexOptions.Compiled);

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

    private static IEnumerable<string> ViewFiles() => Directory
        .EnumerateFiles(Path.Combine(RepoRoot, "src/AlbionProfit.App/Views"), "*.xaml")
        .OrderBy(p => p, StringComparer.Ordinal);

    // ---- Finding 3 -------------------------------------------------------------------------

    [Fact]
    public void Finding3_ModuleViewInputsHaveAutomationNames()
    {
        // A shared style bridges UIA Name from Tag; named form styles inherit it via BasedOn.
        var controls = Read("src/AlbionProfit.App/Styles/Controls.xaml");
        Assert.Contains("x:Key=\"AutomationNamedStyle\"", controls);
        Assert.Contains("AutomationProperties.Name\" Value=\"{Binding Tag, RelativeSource={RelativeSource Self}}\"", controls);
        Assert.Equal(5, Regex.Matches(controls, "BasedOn=\"{StaticResource AutomationNamedStyle}\"").Count);

        var unnamed = new List<string>();
        var seen = 0;
        foreach (var file in ViewFiles())
        {
            var text = File.ReadAllText(file);
            foreach (Match match in InteractiveElement.Matches(text))
            {
                seen++;
                var attrs = match.Groups[2].Value;
                var hasName = attrs.Contains("AutomationProperties.Name=", StringComparison.Ordinal)
                              || attrs.Contains("AutomationProperties.LabeledBy=", StringComparison.Ordinal)
                              || Regex.IsMatch(attrs, @"\bTag\s*=");
                if (!hasName)
                {
                    var line = text.Substring(0, match.Index).Count(c => c == '\n') + 1;
                    unnamed.Add($"{Path.GetFileName(file)}:{line} <{match.Groups[1].Value}>");
                }
            }
        }

        Assert.True(seen >= 200, $"Expected to inspect the module views, found only {seen} interactive controls.");
        Assert.Empty(unnamed);
    }

    // ---- Finding 4 -------------------------------------------------------------------------

    [Fact]
    public void Finding4_NavigationToggleIsNamedAndFocusVisible()
    {
        var nav = Read("src/AlbionProfit.App/Styles/TabControlStyles.xaml");
        Assert.Contains("AutomationProperties.Name\" Value=\"Toggle navigation menu\"", nav);
        Assert.Contains("Property=\"IsKeyboardFocused\" Value=\"True\"", nav);
        Assert.Contains("Property=\"IsKeyboardFocusWithin\" Value=\"True\"", nav);
        Assert.Contains("SolidColorBrush.Border.Focus", nav);
        Assert.Contains("x:Name=\"ToggleBorder\"", nav);
    }

    // ---- Finding 5 -------------------------------------------------------------------------

    [Fact]
    public void Finding5_CountdownCancelIsTheCancelButton()
    {
        var xaml = Read("src/AlbionProfit.App/Views/CountdownWindow.xaml");
        Assert.Contains("IsCancel=\"True\"", xaml);
        Assert.Contains("Click=\"Cancel_Click\"", xaml);
        // IsCancel is exactly what wires Esc to the button; a real key send needs a shown window.
    }
}
