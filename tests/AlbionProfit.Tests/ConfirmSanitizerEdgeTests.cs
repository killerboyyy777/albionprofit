using System.Reflection;
using AlbionProfit.App.Capture;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>URL and path-boundary edges of CaptureLog.SanitizePaths.</summary>
public sealed class ConfirmSanitizerEdgeTests
{
    private static string Sanitize(string message) =>
        (string)typeof(CaptureLog).GetMethod("SanitizePaths",
            BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [message])!;

    [Fact]
    public void UrlStopsAtCommaSoGluedPathIsRedacted()
    {
        var output = Sanitize(@"http://example.com/x,C:\a\b failed");
        Assert.Contains("http://example.com/x,", output, StringComparison.Ordinal);
        Assert.DoesNotContain("C:\\", output, StringComparison.Ordinal);
        Assert.Contains("b", output, StringComparison.Ordinal);
    }

    [Fact]
    public void FileSchemeUrlIsUntouched()
    {
        Assert.Equal("file:///C:/a/b failed", Sanitize("file:///C:/a/b failed"));
    }

    [Fact]
    public void DriveRelativePathKeepsOnlyFinalSegment()
    {
        var output = Sanitize(@"C:relative\path failed");
        Assert.DoesNotContain("relative\\", output, StringComparison.Ordinal);
        Assert.Contains("path", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoubledSeparatorInsideUncKeepsFinalSegment()
    {
        var output = Sanitize(@"\\server\share\\double\slash\file");
        Assert.DoesNotContain("server", output, StringComparison.Ordinal);
        Assert.DoesNotContain("double", output, StringComparison.Ordinal);
        Assert.Contains("file", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DriveSlashUncKeepsDriveSegmentAndSlash()
    {
        var output = Sanitize(@"C:\one\ / \\server\share\two\");
        Assert.Contains("one", output, StringComparison.Ordinal);
        Assert.Contains("/", output, StringComparison.Ordinal);
        Assert.DoesNotContain("server", output, StringComparison.Ordinal);
        Assert.Contains("two", output, StringComparison.Ordinal);
    }
}
