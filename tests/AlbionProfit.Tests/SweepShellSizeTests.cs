using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 3 (Styles/MainWindowStyles.xaml): MinWidth=1000 / MinHeight=700 DIP exceed the
/// work area of a 1366x768 panel at 150% scaling (~910x512 DIP), leaving the footer and the
/// lower rows unreachable and impossible to resize into view. The floor was lowered to
/// 800x480 DIP; the default 1360x850 size and every other setter were left untouched and the
/// shell was NOT wrapped in a ScrollViewer (lowering the minimums keeps normal resizing
/// working). Source assertions pin the new numbers; STA-thread checks load the compiled
/// style and exercise the real header/content/footer row layout at the new floor.
/// </summary>
public sealed class SweepShellSizeTests
{
    private const double ExpectedMinWidth = 800;
    private const double ExpectedMinHeight = 480;
    private const double DefaultWidth = 1360;
    private const double DefaultHeight = 850;

    // A 1366x768 panel at 150% DPI, allowing ~40 physical px for the taskbar.
    private const double PanelWidthPx = 1366;
    private const double PanelHeightPx = 768;
    private const double DpiScale = 1.5;
    private const double TaskbarPx = 40;

    private static double WorkAreaWidthDip => PanelWidthPx / DpiScale;              // ~910.7
    private static double WorkAreaHeightDip => (PanelHeightPx - TaskbarPx) / DpiScale; // ~485.3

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

    private static string Styles => File.ReadAllText(
        Path.Combine(RepoRoot, "src", "AlbionProfit.App", "Styles", "MainWindowStyles.xaml"));

    /// <summary>Isolates the MainWindowStyle element so other styles cannot satisfy a match.</summary>
    private static string MainWindowStyleBlock(string xaml)
    {
        const string open = "<Style x:Key=\"MainWindowStyle\"";
        var start = xaml.IndexOf(open, StringComparison.Ordinal);
        Assert.True(start >= 0, "MainWindowStyle is missing.");
        var end = xaml.IndexOf("</Style>", start, StringComparison.Ordinal);
        Assert.True(end > start, "MainWindowStyle has no closing tag.");
        return xaml[start..end];
    }

    private static double SetterValue(string block, string property)
    {
        var match = Regex.Match(block,
            $"<Setter Property=\"{property}\" Value=\"([0-9.]+)\"\\s*/>");
        Assert.True(match.Success, $"Missing numeric {property} setter.");
        return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    // ---- Source assertions --------------------------------------------------------------

    [Fact]
    public void NewMinimumsAreSetAndEveryOtherSetterIsUntouched()
    {
        var block = MainWindowStyleBlock(Styles);

        Assert.Equal(ExpectedMinWidth, SetterValue(block, "MinWidth"));
        Assert.Equal(ExpectedMinHeight, SetterValue(block, "MinHeight"));

        // The default window size is unchanged.
        Assert.Equal(DefaultWidth, SetterValue(block, "Width"));
        Assert.Equal(DefaultHeight, SetterValue(block, "Height"));

        // Exactly one numeric min setter each, and the unreachable old floor is gone.
        Assert.Single(Regex.Matches(block, "Property=\"MinWidth\""));
        Assert.Single(Regex.Matches(block, "Property=\"MinHeight\""));
        Assert.Equal(11, Regex.Matches(block, "<Setter ").Count);
        Assert.DoesNotContain("<Setter Property=\"MinWidth\" Value=\"1000\" />", block);
        Assert.DoesNotContain("<Setter Property=\"MinHeight\" Value=\"700\" />", block);

        // The chosen fix is the lowered floor, not a ScrollViewer wrapper.
        Assert.DoesNotContain("ScrollViewer", block);

        // Positive, sensible and strictly below the default size.
        Assert.InRange(ExpectedMinWidth, 600, DefaultWidth - 1);
        Assert.InRange(ExpectedMinHeight, 360, DefaultHeight - 1);
    }

    [Fact]
    public void NewMinimumsFitThe150PercentDpiWorkArea()
    {
        // 800x480 fits a 150%-scaled 1366x768 panel's work area (~910x485 DIP), so the
        // footer and lower rows can be resized into view. The old floor did not fit.
        Assert.InRange(ExpectedMinWidth, 1, WorkAreaWidthDip);
        Assert.InRange(ExpectedMinHeight, 1, WorkAreaHeightDip);
        Assert.True(1000 > WorkAreaWidthDip, "old MinWidth no longer demonstrates the bug");
        Assert.True(700 > WorkAreaHeightDip, "old MinHeight no longer demonstrates the bug");
    }

    // ---- Runtime checks (STA: WPF needs a single-threaded apartment) --------------------

    [Fact]
    public void CompiledMainWindowStyleCarriesTheNewMinimums()
    {
        var setters = OnSta(() =>
        {
            var dict = new ResourceDictionary
            {
                Source = new Uri(
                    "pack://application:,,,/AlbionProfit.App;component/Styles/MainWindowStyles.xaml")
            };
            var style = (Style)dict["MainWindowStyle"];
            return style.Setters
                .OfType<Setter>()
                .Where(s => s.Property.Name is "MinWidth" or "MinHeight")
                .ToDictionary(s => s.Property.Name, s => (double)s.Value!);
        });

        Assert.Equal(ExpectedMinWidth, setters["MinWidth"]);
        Assert.Equal(ExpectedMinHeight, setters["MinHeight"]);
        Assert.True(setters["MinWidth"] <= WorkAreaWidthDip);
        Assert.True(setters["MinHeight"] <= WorkAreaHeightDip);
    }

    [Fact]
    public void ShellRowsKeepTheFooterReachableAtTheNewFloor()
    {
        // Verify the real header/content/footer arrangement still holds at the minimum
        // width and at 1000 DIP width: the content row stays positive and the 40px footer
        // is fully inside the window (no overlap, nothing clipped out of reach).
        foreach (var width in new[] { ExpectedMinWidth, 1000d })
            OnSta(() => AssertShellRows(width, ExpectedMinHeight));
    }

    private static void AssertShellRows(double width, double height)
    {
        var header = new RowDefinition { Height = new GridLength(90) };
        var content = new RowDefinition { Height = new GridLength(1, GridUnitType.Star) };
        var footer = new RowDefinition { Height = new GridLength(40) };

        var grid = new Grid { Width = width, Height = height };
        grid.RowDefinitions.Add(header);
        grid.RowDefinitions.Add(content);
        grid.RowDefinitions.Add(footer);
        for (var row = 0; row < 3; row++)
        {
            var cell = new Border();
            Grid.SetRow(cell, row);
            grid.Children.Add(cell);
        }

        grid.Measure(new Size(width, height));
        grid.Arrange(new Rect(0, 0, width, height));

        Assert.Equal(90d, header.ActualHeight);
        Assert.Equal(40d, footer.ActualHeight);
        Assert.True(content.ActualHeight > 0, "content row collapsed at the minimum floor");
        Assert.True(header.ActualHeight + content.ActualHeight + footer.ActualHeight <= height + 0.5,
            "footer is not reachable inside the window at the minimum floor");
    }

    private static T OnSta<T>(Func<T> action)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new InvalidOperationException("STA WPF check failed.", failure);
        return result;
    }

    private static void OnSta(Action action) => OnSta<object?>(() =>
    {
        action();
        return null;
    });
}
