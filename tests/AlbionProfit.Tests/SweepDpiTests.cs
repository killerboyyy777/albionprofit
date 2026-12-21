using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using AppController = AlbionProfit.App.Common.WindowChromeController;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Regressions for sweep findings 2 and 4 in WindowChromeController.
///
/// Finding 2: without a PerMonitorV2 manifest the process is system-DPI aware and
/// moving the window to a 150% monitor bitmap-scales it, while the chrome keeps
/// converting DIPs with the original monitor's scale. The manifest and the
/// WM_DPICHANGED cache refresh are contracts, so they are asserted from source;
/// the message handling itself is pure once wParam is known and is exercised at
/// runtime against the compiled hook below.
///
/// Finding 4: the primary monitor's DIP work area cannot be paired with a cursor
/// in physical virtual-desktop coordinates. The restore ratio must come from the
/// monitor under the cursor; the pure ratio math is exercised at runtime and the
/// P/Invoke wiring is asserted from source.
/// </summary>
public sealed class SweepDpiTests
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

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    /// <summary>Extracts a method body by signature using brace matching.</summary>
    private static string Method(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method signature not found: {signature}");
        var open = source.IndexOf('{', start);
        Assert.True(open >= 0, $"Method body not found: {signature}");
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source[open..(i + 1)];
            }
        }
        throw new InvalidOperationException($"Unbalanced braces for: {signature}");
    }

    // ---- Finding 2 -------------------------------------------------------------------------

    [Fact]
    public void Finding2_ManifestDeclaresPerMonitorV2AndProjectReferencesIt()
    {
        var manifest = Read("src/AlbionProfit.App/app.manifest");

        Assert.Contains("<dpiAware", manifest);
        Assert.Contains(">true/pm</dpiAware>", manifest);
        Assert.Contains("<dpiAwareness", manifest);
        Assert.Contains(">PerMonitorV2</dpiAwareness>", manifest);
        Assert.Contains("http://schemas.microsoft.com/SMI/2016/WindowsSettings", manifest);
        Assert.Contains("<application xmlns=\"urn:schemas-microsoft-com:asm.v3\">", manifest);

        var csproj = Read("src/AlbionProfit.App/AlbionProfit.App.csproj");
        Assert.Contains("<ApplicationManifest>app.manifest</ApplicationManifest>", csproj);
    }

    [Fact]
    public void Finding2_HitTestAndDragUseTheDpiCacheRefreshedByWmDpiChanged()
    {
        var src = Source("Common", "WindowChromeController.cs");
        Assert.Contains("private const int WmDpiChanged = 0x02E0;", src);

        var wndProc = Method(src, "private IntPtr WndProc(");
        Assert.Contains("if (message == WmDpiChanged)", wndProc);
        Assert.Contains("_dpi = ", wndProc);
        Assert.Contains("dpiX / 96d", wndProc);
        Assert.Contains("dpiY / 96d", wndProc);
        // Nothing in the hot path reads the stale per-call DPI any more.
        Assert.DoesNotContain("VisualTreeHelper.GetDpi", wndProc);

        // The existing resize edge / caption logic is untouched.
        Assert.Contains("if (message != WmNcHitTest", wndProc);
        Assert.Contains("HtTopLeft", wndProc);
        Assert.Contains("HtBottomRight", wndProc);
        Assert.Contains("headerPhysical = _headerHeight * scale.DpiScaleY", wndProc);

        var drag = Method(src, "public void ContinueHeaderDrag(");
        Assert.Contains("var scale = _dpi.DpiScaleX;", drag);
        Assert.DoesNotContain("VisualTreeHelper.GetDpi", drag);

        // The cache is seeded once when the HWND becomes available.
        var init = Method(src, "private void Window_SourceInitialized(");
        Assert.Contains("_dpi = VisualTreeHelper.GetDpi(_window);", init);
    }

    [Fact]
    public void Finding2_SendingWmDpiChangedUpdatesTheCachedScaleAtRuntime()
    {
        // An uninitialized controller is enough: the WM_DPICHANGED branch only
        // decodes wParam and writes the cache, touching neither window nor dispatcher.
        var controller = (AppController)RuntimeHelpers.GetUninitializedObject(typeof(AppController));
        var dpiField = typeof(AppController).GetField("_dpi", BindingFlags.NonPublic | BindingFlags.Instance)!;
        dpiField.SetValue(controller, new DpiScale(1d, 1d));

        var wndProc = typeof(AppController).GetMethod("WndProc", BindingFlags.NonPublic | BindingFlags.Instance)!;
        // 144 DPI == 150%; LOWORD carries X, HIWORD carries Y.
        var wParam = 144 | (144 << 16);
        object[] args = [IntPtr.Zero, 0x02E0, new IntPtr(wParam), IntPtr.Zero, false];

        wndProc.Invoke(controller, args);

        var updated = (DpiScale)dpiField.GetValue(controller)!;
        Assert.Equal(1.5d, updated.DpiScaleX, 5);
        Assert.Equal(1.5d, updated.DpiScaleY, 5);
        // The message is observed but not swallowed: Windows still applies the
        // suggested rectangle from lParam.
        Assert.False((bool)args[4]);
    }

    // ---- Finding 4 -------------------------------------------------------------------------

    [Fact]
    public void Finding4_RestoreUsesTheMonitorUnderTheCursorInsteadOfPrimaryWorkArea()
    {
        var src = Source("Common", "WindowChromeController.cs");

        // The P/Invoke chain and the WORK rect are present.
        Assert.Contains("private static extern IntPtr MonitorFromPoint(", src);
        Assert.Contains("private static extern bool GetMonitorInfo(", src);
        Assert.Contains("MonitorDefaultToNearest", src);
        Assert.Contains("public Rect RcWork;", src);

        var restore = Method(src, "private void RestoreProportionallyUnder(");
        Assert.DoesNotContain("SystemParameters.WorkArea", restore);
        Assert.Contains("GetWorkAreaUnder(cursor)", restore);
        Assert.Contains("ComputeWorkAreaRatio(", restore);

        // The sizing math after the ratios is unchanged.
        Assert.Contains("_window.ActualWidth * dpi.DpiScaleX", restore);
        Assert.Contains("_window.Left = (cursor.X - ratioX * width) / dpi.DpiScaleX;", restore);
        Assert.Contains("_window.Top = (cursor.Y - ratioY * height) / dpi.DpiScaleY;", restore);
    }

    [Fact]
    public void Finding4_RatioIsComputedInPhysicalPixelsFromTheMonitorsWorkRect()
    {
        var helper = typeof(AppController).GetMethod(
            "ComputeWorkAreaRatio", BindingFlags.NonPublic | BindingFlags.Static)!;

        (double X, double Y) Ratio(int cx, int cy, int left, int top, int right, int bottom)
        {
            var result = ((double, double))helper.Invoke(null, [cx, cy, left, top, right, bottom])!;
            return (result.Item1, result.Item2);
        }

        // A 1600x1400 work area on the secondary monitor starting at x=1920
        // (taskbar removed). A cursor at its centre yields 0.5/0.5, not a
        // clamped 1.0 as it would against the primary monitor's 1920x1040 rect.
        var onSecondary = Ratio(2720, 700, 1920, 0, 3520, 1400);
        Assert.Equal(0.5d, onSecondary.X, 5);
        Assert.Equal(0.5d, onSecondary.Y, 5);

        var againstPrimary = Ratio(2720, 700, 0, 0, 1920, 1040);
        Assert.Equal(1d, againstPrimary.X, 5);

        // Off-monitor points clamp instead of producing a ratio outside [0, 1].
        var beyond = Ratio(4000, 1600, 1920, 0, 3520, 1400);
        Assert.Equal(1d, beyond.X, 5);
        Assert.Equal(1d, beyond.Y, 5);

        var before = Ratio(100, 100, 1920, 0, 3520, 1400);
        Assert.Equal(0d, before.X, 5);

        // A degenerate work rect must not divide by zero.
        var degenerate = Ratio(100, 100, 0, 0, 0, 0);
        Assert.Equal(1d, degenerate.X, 5);
        Assert.Equal(1d, degenerate.Y, 5);
    }
}
