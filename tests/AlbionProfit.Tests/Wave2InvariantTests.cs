using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Services;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Wave-2 P2 findings 15-17: the price floor must zero cheap asks, the Black Market page
/// title must match its tab, and every navigation glyph must come from one MDL2 family and
/// actually render (no tofu) at the design system's 125% DPI.
/// </summary>
public sealed class Wave2InvariantTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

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

    // ---- Finding 15 ---------------------------------------------------------------

    [Fact]
    public void BelowFloorAsksReturnZeroButKeepSuspiciousAndSource()
    {
        var cleaner = new PriceCleaner();
        const long normal = 1000;

        // 400 is below the 0.5x floor (500). It must never reach a calculator as a
        // cheap price, but it stays flagged and keeps its diagnostic source label.
        var below = cleaner.CleanAsk(400, normal, Now, Now, PriceKind.CityAsk);
        Assert.Equal(0, below.Value);
        Assert.True(below.Suspicious);
        Assert.Equal("CityAsk", below.Source);
        Assert.Equal(-60d, below.SpikePercent, 6);

        // Exactly at the floor is a legitimate price and stays usable.
        var atFloor = cleaner.CleanAsk(500, normal, Now, Now, PriceKind.CityAsk);
        Assert.Equal(500, atFloor.Value);
        Assert.False(atFloor.Suspicious);

        // Well above the floor is untouched (still subject to the normal 1.4x cap).
        var ok = cleaner.CleanAsk(700, normal, Now, Now, PriceKind.CityAsk);
        Assert.Equal(700, ok.Value);
        Assert.False(ok.Suspicious);
    }

    // ---- Finding 16 ---------------------------------------------------------------

    [Fact]
    public void BlackMarketPageTitleMatchesTheTabLabel()
    {
        var xaml = Read("src/AlbionProfit.App/Views/BlackMarketView.xaml");
        var title = Regex.Match(xaml, @"ModuleTitleStyle\}"" Text=""([^""]+)""");
        Assert.True(title.Success, "Black Market page is missing its ModuleTitleStyle title.");

        var tab = ModuleCatalog.GetModules().Single(module =>
            module.Title.Contains("Black Market", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Black Market", tab.Title);
        Assert.Equal(tab.Title, title.Groups[1].Value); // exact, including capitalisation
        Assert.DoesNotContain("Text=\"Black market\"", xaml);
    }

    // ---- Finding 17 ---------------------------------------------------------------

    [Fact]
    public void CatalogGlyphsBelongToOneMdl2Family()
    {
        var modules = ModuleCatalog.GetModules();
        Assert.Equal(21, modules.Count);

        var glyphs = modules.Select(module => module.Glyph).ToArray();
        foreach (var glyph in glyphs)
        {
            Assert.Single(glyph); // one BMP codepoint, not a surrogate pair or combined mark
            var cp = char.ConvertToUtf32(glyph, 0);
            Assert.InRange(cp, 0xE000, 0xF8FF); // Private Use Area used by Segoe MDL2 Assets
        }
        Assert.Equal(glyphs.Length, glyphs.Distinct(StringComparer.Ordinal).Count());

        // The catalog and the shell's canonical title-to-glyph map must agree, so the
        // compatibility remap in MainWindow is now idempotent rather than load-bearing.
        var shell = Read("src/AlbionProfit.App/Views/MainWindow.xaml.cs");
        var shellGlyphs = Regex.Matches(shell, @"\[""([^""]+)""\] = ""\\u([A-F0-9]{4})""")
            .ToDictionary(
                match => match.Groups[1].Value,
                match => ((char)Convert.ToInt32(match.Groups[2].Value, 16)).ToString());
        foreach (var module in modules)
            Assert.Equal(shellGlyphs[module.Title], module.Glyph);

        // The shared navigation style is the one family that renders those codepoints.
        var nav = Read("src/AlbionProfit.App/Styles/TabControlStyles.xaml");
        Assert.Contains("FontFamily=\"Segoe MDL2 Assets\"", nav);
        Assert.DoesNotContain("Segoe UI Symbol", nav);
    }

    [Fact]
    public void CatalogGlyphsRenderWithoutTofuAt125PercentDpi()
    {
        const double pixelsPerDip = 1.25; // 125% DPI == 120 px/in from a 96 px/in baseline
        const double emSize = 15;

        var unreadable = OnSta(() =>
        {
            var family = new FontFamily("Segoe MDL2 Assets");
            var typeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            if (!typeface.TryGetGlyphTypeface(out var glyphTypeface))
                return new List<string> { "Segoe MDL2 Assets is not installed on this machine." };

            var failures = new List<string>();
            foreach (var module in ModuleCatalog.GetModules())
            {
                var cp = char.ConvertToUtf32(module.Glyph, 0);
                if (!glyphTypeface.CharacterToGlyphMap.TryGetValue((ushort)cp, out var index))
                {
                    failures.Add($"{module.Title}: U+{cp:X4} has no glyph in Segoe MDL2 Assets (tofu).");
                    continue;
                }
                // A real glyph has a positive advance; scaling it to 125% DPI must stay positive.
                var advanceAt125 = glyphTypeface.AdvanceWidths[index] * emSize * pixelsPerDip;
                if (!(advanceAt125 > 0))
                    failures.Add($"{module.Title}: U+{cp:X4} has no width at 125% DPI.");
            }
            return failures;
        });

        Assert.Empty(unreadable);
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
            throw new InvalidOperationException("STA render check failed.", failure);
        return result;
    }
}
