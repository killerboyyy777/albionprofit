using System.Reflection;
using AlbionProfit.App.Capture;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Exact-output regression tests for URL and path-boundary sanitization.</summary>
public sealed class ConfirmSanitizerEdgeTests
{
    private static string Sanitize(string message) =>
        (string)typeof(CaptureLog).GetMethod("SanitizePaths",
            BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [message])!;

    [Fact]
    public void UrlStopsAtCommaSoGluedPathIsRedacted()
    {
        var output = Sanitize(@"http://example.com/x,C:\a\b failed");
        Assert.Equal("http://example.com/x,b failed", output);
    }

    [Fact]
    public void FileSchemeUrlIsUntouched()
    {
        Assert.Equal("file:///C:/a/b failed", Sanitize("file:///C:/a/b failed"));
    }

    [Fact]
    public void DriveRelativePathKeepsOnlyFinalSegment()
    {
        Assert.Equal("foo", Sanitize(@"C:foo"));
        Assert.Equal("path failed", Sanitize(@"C:relative\path failed"));
    }

    [Fact]
    public void DoubledSeparatorInsideUncKeepsFinalSegment()
    {
        Assert.Equal("file", Sanitize(@"\\server\share\\double\slash\file"));
        Assert.Equal(string.Empty, Sanitize(@"\\srv\share\\"));
    }

    [Fact]
    public void DriveThenUncKeepsProseAndDropsBothPaths()
    {
        Assert.Equal("  two", Sanitize(@"C:\one\ / \\server\share\two\"));
    }

    [Fact]
    public void UncRootsAreDroppedWhileProseSurvives()
    {
        Assert.Equal(string.Empty, Sanitize(@"\\server\share"));
        Assert.Equal(string.Empty, Sanitize(@"\\server\share\"));
        Assert.Equal(string.Empty, Sanitize(@"\\server"));
        Assert.Equal(" failed", Sanitize(@"\\server\share failed"));
    }

    [Fact]
    public void DoubledSeparatorInUncRootIsDropped()
    {
        Assert.Equal(string.Empty, Sanitize(@"\\server\\share"));
    }

    [Fact]
    public void TrailingSeparatorRunIsAbsorbed()
    {
        Assert.Equal("b", Sanitize(@"C:\a\b\\"));
        Assert.Equal(" b", Sanitize(@"\\server\share\a \ b"));
    }

    [Fact]
    public void DirectoryBeforeProseIsDropped()
    {
        Assert.Equal(" file", Sanitize(@"C:\dir\ file"));
        Assert.Equal(" file", Sanitize(@"\\server\share\ file"));
        Assert.Equal(" file", Sanitize(@"C:\Users\Jona\ file"));
        Assert.Equal(" failed", Sanitize(@"C:\one \ failed"));
    }
}
