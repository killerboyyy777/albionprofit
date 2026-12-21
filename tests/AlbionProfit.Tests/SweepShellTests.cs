using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using AppClass = AlbionProfit.App.App;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Regressions for the shell sweep findings 9 and 10.
///
/// Finding 9 (App.xaml.cs): while async cleanup is in flight a second close must keep
/// cancelling instead of slipping through the old early return and letting the window
/// close / Shutdown run before journal cancel, bus drain, session close and checkpoint.
///
/// Finding 10 (Views/MainWindow.xaml.cs): the chrome controller must not be disposed on
/// Closing, which App cancels — the still-visible window would lose drag/maximize/resize
/// hooks for the rest of cleanup. It is disposed on Closed instead.
///
/// The first-close path (e.Cancel + ExitAsync) and a fully rendered window cannot be
/// exercised here: they need a live STA WPF dispatcher and a fully initialized
/// AppServices graph (datasets, SQLite stores, network). Those paths are covered by
/// source assertions. The second-close path itself is pure once _cleanupStarted is set,
/// so it IS exercised at runtime below on an uninitialized App instance — no dispatcher
/// or initialized services required.
/// </summary>
public sealed class SweepShellTests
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

    private static int Occurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    // ---- Finding 9 -------------------------------------------------------------------------

    [Fact]
    public void Finding9_SecondCloseCancelsAndNeverShutsDownFromTheHandler()
    {
        var app = Source("App.xaml.cs");
        var closing = Method(app, "void Window_Closing(");

        // Both the first close and the in-flight-cleanup close cancel the event.
        Assert.Equal(2, Occurrences(closing, "e.Cancel = true;"));
        // The cleanup branch cancels AND returns before ExitAsync can be started again.
        Assert.Contains("if (_cleanupStarted) { e.Cancel = true; return; }", closing);
        Assert.True(closing.IndexOf("if (_cleanupStarted)", StringComparison.Ordinal)
                    < closing.IndexOf("_ = ExitAsync();", StringComparison.Ordinal));
        Assert.Contains("_ = ExitAsync();", closing);

        // No direct Shutdown from the closing handler: ExitAsync's Shutdown closes the
        // window only after cleanup (journal cancel, bus drain, session close, checkpoint).
        Assert.DoesNotContain("Shutdown(", closing);
    }

    [Fact]
    public void Finding9_SecondCloseDuringCleanupStillCancelsAtRuntime()
    {
        // The buggy code was `if (_cleanupStarted) return;` — a second Close() during
        // cleanup left e.Cancel false, the window closed and Shutdown ran too early.
        //
        // With the fix this second-close branch is pure: it only reads the flag and sets
        // e.Cancel. So it can be exercised against the REAL compiled handler without a
        // live dispatcher or initialized services. An uninitialized App avoids the
        // single-Application-per-AppDomain restriction and the WPF startup path;
        // invoking the handler touches no dispatcher/service state on this branch.
        var app = (AppClass)RuntimeHelpers.GetUninitializedObject(typeof(AppClass));
        var flag = typeof(AppClass).GetField("_cleanupStarted", BindingFlags.NonPublic | BindingFlags.Instance)!;
        flag.SetValue(app, true);

        var handler = typeof(AppClass).GetMethod("Window_Closing", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // Two Close() calls while cleanup is in flight: both must stay cancelled so the
        // window remains visible and no second shutdown path is triggered.
        var e = new CancelEventArgs(false);
        handler.Invoke(app, [null, e]);
        Assert.True(e.Cancel);

        e.Cancel = false; // a fresh, independent Close() event
        handler.Invoke(app, [null, e]);
        Assert.True(e.Cancel);
    }

    // ---- Finding 10 ------------------------------------------------------------------------

    [Fact]
    public void Finding10_ChromeDisposalIsWiredToClosedNotClosing()
    {
        var shell = Source("Views", "MainWindow.xaml.cs");

        // The chrome is disposed exactly once, on Closed — never from the cancelable
        // Closing event, which fires repeatedly during cleanup while the window stays up.
        Assert.Contains("Closed += MainWindow_Closed;", shell);
        Assert.DoesNotContain("Closing += MainWindow_Closing;", shell);
        Assert.DoesNotContain("MainWindow_Closing", shell);
        Assert.Equal(1, Occurrences(shell, "_chrome.Dispose()"));
        Assert.Contains("private void MainWindow_Closed(object? sender, EventArgs e) => _chrome.Dispose();", shell);

        // Other window behaviour is untouched: header drag, maximize and the buttons.
        Assert.Contains("Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)", shell);
        Assert.Contains("Header_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)", shell);
        Assert.Contains("Header_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)", shell);
        Assert.Contains("MinimizeButton_Click(object sender, RoutedEventArgs e)", shell);
        Assert.Contains("MaximizeButton_Click(object sender, RoutedEventArgs e)", shell);
        Assert.Contains("CloseButton_Click(object sender, RoutedEventArgs e) => Close();", shell);
    }
}
