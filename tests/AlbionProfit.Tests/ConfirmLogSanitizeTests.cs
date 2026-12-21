using AlbionProfit.App.Capture;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 9: an unquoted absolute path with spaces must be reduced to its final
/// segment. The old bare branch stopped at the first space, so stripping the drive
/// token left directory fragments (e.g. "Program Files\...\app.db") in the log.
/// </summary>
public sealed class ConfirmLogSanitizeTests
{
    private static void AssertSanitized(string message, string expectedFileName)
    {
        var sanitized = CaptureLog.SanitizePaths(message);

        Assert.DoesNotMatch(@"[A-Za-z]:[\\/]", sanitized);          // no drive letter
        Assert.DoesNotContain("Users\\", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", sanitized, StringComparison.Ordinal); // no directory fragments
        Assert.Contains(expectedFileName, sanitized, StringComparison.Ordinal);

        // Idempotence: an already-reduced file name must not change on a second pass.
        Assert.Equal(sanitized, CaptureLog.SanitizePaths(sanitized));
    }

    [Fact]
    public void QuotedPathWithSpacesReducesToFileName()
    {
        AssertSanitized(
            "Could not find file 'C:\\Program Files\\MyApp\\Users\\bob\\app.db'.",
            "app.db");
    }

    [Fact]
    public void UnquotedPathWithSpacesReducesToFileName()
    {
        AssertSanitized(
            "Could not open C:\\Program Files\\MyApp\\Users\\bob\\app.db, access denied",
            "app.db");

        // Closing paren is another documented terminator of the unquoted branch.
        AssertSanitized(
            "Failed (C:\\Program Files\\MyApp\\Users\\bob\\app.db)",
            "app.db");
    }

    [Fact]
    public void UncPathReducesToFileName()
    {
        AssertSanitized(
            "Cannot read \\\\server\\share\\Users\\bob\\app.db",
            "app.db");
    }

    [Fact]
    public void PlainMessageIsUnchanged()
    {
        const string message = "Network timeout while waiting for the market snapshot";
        Assert.Equal(message, CaptureLog.SanitizePaths(message));
    }
}
