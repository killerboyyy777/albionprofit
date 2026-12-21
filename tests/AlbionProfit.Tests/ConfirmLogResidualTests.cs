using AlbionProfit.App.Capture;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 4: the unquoted branch of AbsolutePathToken was greedy up to the next
/// quote/newline/comma/semicolon/closing paren, so "Could not open C:\a\b.db failed"
/// reduced the whole tail to "failed" and lost the useful file name. The unquoted
/// match now ends at the last path segment (its .\ext), so the file name survives and
/// trailing prose is left intact. Quoted/bare/UNC handling and idempotence are kept.
/// </summary>
public sealed class ConfirmLogResidualTests
{
    private static void AssertSanitized(string message, string expectedFileName,
        string? trailingProse = null)
    {
        var sanitized = CaptureLog.SanitizePaths(message);

        Assert.DoesNotMatch(@"[A-Za-z]:[\\/]", sanitized);              // no drive letter
        Assert.DoesNotContain("Users\\", sanitized, StringComparison.Ordinal); // no user dir
        Assert.DoesNotContain("\\", sanitized, StringComparison.Ordinal);      // no dir fragments
        Assert.Contains(expectedFileName, sanitized, StringComparison.Ordinal);

        if (trailingProse is not null)
            Assert.Contains(trailingProse, sanitized, StringComparison.Ordinal);

        // Idempotence: an already-reduced file name must not change on a second pass.
        Assert.Equal(sanitized, CaptureLog.SanitizePaths(sanitized));
    }

    [Fact]
    public void UnquotedPathKeepsFileNameAndTrailingProse()
    {
        AssertSanitized(
            "Could not open C:\\a\\b.db failed",
            "b.db",
            " failed");
    }

    [Fact]
    public void UnquotedPathWithSpacesKeepsFileNameAndTrailingProse()
    {
        AssertSanitized(
            "Could not open C:\\Program Files\\MyApp\\Users\\bob\\app.db failed to read",
            "app.db",
            " failed to read");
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
    public void PlainMessageIsUnchanged()
    {
        const string message = "Network timeout while waiting for the market snapshot";
        Assert.Equal(message, CaptureLog.SanitizePaths(message));
    }
}
