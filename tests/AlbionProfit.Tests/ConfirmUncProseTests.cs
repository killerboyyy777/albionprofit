using AlbionProfit.App.Capture;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Findings 3 and 4 for the noext branch of AbsolutePathToken. The UNC root stops an
/// unquoted "\\server\share\My Docs\file" from leaking "My Docs\file", and the prefix
/// stops at a second path so the first path's final segment and the prose between the
/// two paths are no longer swallowed by one long match. The .ext, quoted and bare
/// branches and idempotence are kept as regression guards.
/// </summary>
public sealed class ConfirmUncProseTests
{
    private static void AssertNoPathFragments(string sanitized)
    {
        Assert.DoesNotMatch(@"[A-Za-z]:[\\/]", sanitized);
        Assert.DoesNotContain("\\", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void UnquotedUncWithSpacesReducesToFinalSegment()
    {
        const string message = @"Cannot read \\server\share\My Docs\file failed";

        var sanitized = CaptureLog.SanitizePaths(message);

        Assert.Equal("Cannot read file failed", sanitized);
        Assert.DoesNotContain(@"My Docs\", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\\server\", sanitized, StringComparison.Ordinal);
        AssertNoPathFragments(sanitized);
        Assert.Equal(sanitized, CaptureLog.SanitizePaths(sanitized));
    }

    [Fact]
    public void TwoDrivePathsKeepFirstSegmentAndInterPathProse()
    {
        const string message = @"Could not open C:\a\b failed: C:\c\d also failed";

        var sanitized = CaptureLog.SanitizePaths(message);

        // The old greedy prefix swallowed both paths and produced
        // "Could not open d also failed": "b" and "failed:" were lost.
        Assert.Contains("b failed:", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("Could not open d also failed", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\a\", sanitized, StringComparison.Ordinal);

        // The prefix now ends at the second path, so the remaining tail is reduced on
        // the next pass; both final segments and "failed:" then survive.
        var converged = CaptureLog.SanitizePaths(sanitized);
        Assert.Equal("Could not open b failed: d also failed", converged);
        AssertNoPathFragments(converged);
        Assert.Equal(converged, CaptureLog.SanitizePaths(converged));
    }

    [Fact]
    public void TwoExtensionPathsKeepBothSegmentsAndInterPathProse()
    {
        const string message = @"Could not open C:\a\b.db failed: C:\c\d.db also failed";

        var sanitized = CaptureLog.SanitizePaths(message);

        Assert.Equal("Could not open b.db failed: d.db also failed", sanitized);
        AssertNoPathFragments(sanitized);
        Assert.Equal(sanitized, CaptureLog.SanitizePaths(sanitized));
    }

    [Fact]
    public void QuotedUncWithSpacesReducesToFileName()
    {
        const string message = @"Cannot read '\\server\share\My Docs\app.db' failed";

        var sanitized = CaptureLog.SanitizePaths(message);

        Assert.Equal("Cannot read app.db failed", sanitized);
        AssertNoPathFragments(sanitized);
        Assert.Equal(sanitized, CaptureLog.SanitizePaths(sanitized));
    }

    [Fact]
    public void DrivePathWithSpacesReducesToFinalSegmentAndKeepsProse()
    {
        const string message = @"Could not open C:\Program Files\MyApp\data failed";

        var sanitized = CaptureLog.SanitizePaths(message);

        Assert.Equal("Could not open data failed", sanitized);
        Assert.DoesNotContain(@"Program Files\", sanitized, StringComparison.Ordinal);
        AssertNoPathFragments(sanitized);
        Assert.Equal(sanitized, CaptureLog.SanitizePaths(sanitized));
    }

    [Fact]
    public void MixedMessageIsIdempotent()
    {
        const string message =
            @"Cannot read '\\server\share\My Docs\app.db' and C:\Program Files\MyApp\data failed";

        var once = CaptureLog.SanitizePaths(message);
        var twice = CaptureLog.SanitizePaths(once);

        Assert.Equal("Cannot read app.db and data failed", once);
        Assert.Equal(once, twice);
        AssertNoPathFragments(twice);
    }
}
