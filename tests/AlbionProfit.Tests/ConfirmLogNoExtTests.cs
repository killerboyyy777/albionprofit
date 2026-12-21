using AlbionProfit.App.Capture;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 3: the unquoted .ext branch regressed redaction for unquoted spaced paths
/// with no real extension. With no .\ext to stop at, the path fell through to the bare
/// branch (which ends at the first space), leaving directory fragments such as
/// "Program Files\...\data", and a dotted directory like v1.2\file was mistaken for an
/// extension, leaving "v1.2\file" behind. A noext fallback now consumes through the last
/// separator so only the final segment survives, and the .ext branch no longer matches a
/// dotted directory. Quoted/bare/UNC handling and idempotence are kept.
/// </summary>
public sealed class ConfirmLogNoExtTests
{
    private static string AssertSanitized(string message, string expectedFileName,
        string? trailingProse = null)
    {
        var sanitized = CaptureLog.SanitizePaths(message);

        Assert.DoesNotMatch(@"[A-Za-z]:[\\/]", sanitized);              // no drive letter
        Assert.DoesNotContain("\\", sanitized, StringComparison.Ordinal); // no dir fragments
        Assert.Contains(expectedFileName, sanitized, StringComparison.Ordinal);

        if (trailingProse is not null)
            Assert.Contains(trailingProse, sanitized, StringComparison.Ordinal);

        // Idempotence: an already-reduced file name must not change on a second pass.
        Assert.Equal(sanitized, CaptureLog.SanitizePaths(sanitized));
        return sanitized;
    }

    [Fact]
    public void ExtensionlessSpacedPathReducesToFinalSegmentAndKeepsProse()
    {
        var sanitized = AssertSanitized(
            "Could not open C:\\Program Files\\MyApp\\data failed",
            "data",
            " failed");

        Assert.DoesNotContain("Program Files\\", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void DottedDirectoryIsNotMistakenForExtension()
    {
        var sanitized = AssertSanitized(
            "Could not open C:\\a\\v1.2\\file failed",
            "file",
            " failed");

        Assert.DoesNotContain("v1.2\\", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtensionPathStillKeepsFileNameAndTrailingProse()
    {
        AssertSanitized(
            "Could not open C:\\a\\b.db failed",
            "b.db",
            " failed");
    }

    [Fact]
    public void QuotedPathWithSpacesKeepsFileNameAndTrailingProse()
    {
        AssertSanitized(
            "Could not find 'C:\\Program Files\\MyApp\\Users\\bob\\app.db' failed",
            "app.db",
            " failed");
    }

    [Fact]
    public void UncPathKeepsFileNameAndTrailingProse()
    {
        AssertSanitized(
            "Cannot read \\\\server\\share\\Users\\bob\\app.db failed",
            "app.db",
            " failed");
    }

    [Fact]
    public void SanitizingTwiceIsIdempotentForMixedMessage()
    {
        const string message =
            "Could not open C:\\a\\b.db and C:\\Program Files\\MyApp\\data failed";

        var once = CaptureLog.SanitizePaths(message);
        var twice = CaptureLog.SanitizePaths(once);

        Assert.Equal(once, twice);
        Assert.DoesNotMatch(@"[A-Za-z]:[\\/]", twice);
        Assert.DoesNotContain("\\", twice, StringComparison.Ordinal);
        Assert.Contains("b.db", twice, StringComparison.Ordinal);
        Assert.Contains("data", twice, StringComparison.Ordinal);
    }
}
