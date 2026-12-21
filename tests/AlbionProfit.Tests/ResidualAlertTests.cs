using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Services;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Residual alert findings from the final audit sweep: the snooze poll's pending check must
/// cover suppressed entries, shutdown must dispose the AlertCenter, and a throwing Changed
/// subscriber must never fault the timer-created thread-pool callback.
/// </summary>
[Collection("StaticAppServices")]
public sealed class ResidualAlertTests
{
    /// <summary>
    /// Per-test sink that remembers every message, not just the last one, so an unrelated
    /// class writing to the global sink cannot erase the error this test is asserting on.
    /// </summary>
    private sealed class TestErrorSink : ICaptureErrorSink
    {
        private readonly object _gate = new();
        private readonly List<string> _messages = new();

        public string? LastError { get { lock (_gate) return _messages.LastOrDefault(); } }

        public void SetLastError(string? message)
        {
            lock (_gate)
            {
                if (message is not null) _messages.Add(message);
            }
        }

        public bool HasErrorFrom(string source)
        {
            lock (_gate) return _messages.Any(m => m.StartsWith(source + ":", StringComparison.Ordinal));
        }
    }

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

    private static Opportunity Opp(string itemId, double profit) => new(
        Module: "Flip",
        Kind: "Flip",
        ItemId: itemId,
        Target: "Bridgewatch",
        ExpectedProfit: profit,
        RoiPercent: 5,
        SilverPerHour: 1000,
        Risk: 1,
        Effort: 1,
        DataAsOf: DateTimeOffset.UtcNow,
        Confidence: 1);

    // ---- Finding 3: an evicted snooze keeps the expiry poll alive and re-announces once ----

    [Fact]
    public void EvictedSnoozedAlertKeepsTimerPendingAndFiresChangedOnceOnExpiry()
    {
        var now = DateTimeOffset.UtcNow;
        var until = now.AddMinutes(5);
        using var center = new AlertCenter();

        var snoozed = center.Raise(Opp("snoozed-item", profit: 100), now);
        center.Snooze(snoozed.Id, until);

        // Push the snoozed record out of the newest-100 list. It stays in _suppressed only.
        for (var i = 0; i < 101; i++)
            center.Raise(Opp($"filler-{i}", profit: 200 + i), now);

        Assert.DoesNotContain(center.Snapshot(), alert => alert.Id == snoozed.Id);
        Assert.True(center.HasPendingSnooze);
        Assert.True(center.IsSnoozeTimerActive);

        var changed = 0;
        center.Changed += (_, _) => changed++;
        center.CheckSnoozeExpiry(until.AddSeconds(1));

        Assert.Equal(1, changed);
        Assert.Contains(center.Visible(until.AddSeconds(1)), alert => alert.Id == snoozed.Id);
    }

    // ---- Finding 4: shutdown disposes the AlertCenter's expiry timer ----

    [Fact]
    public void StopBackgroundServicesDisposesAlertCenter()
    {
        var source = Read("src/AlbionProfit.App/Services/AppServices.cs");
        var start = source.IndexOf("public static async Task StopBackgroundServicesAsync()", StringComparison.Ordinal);
        Assert.True(start >= 0, "StopBackgroundServicesAsync not found.");
        var end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        Assert.True(end > start, "StopBackgroundServicesAsync body not found.");
        var body = source[start..end];

        Assert.Contains("Alerts.Dispose();", body);
        Assert.DoesNotContain("Alerts?.Dispose();", body);
    }

    // ---- Finding 5: a throwing Changed subscriber is logged, not faulted into the process ----

    [Fact]
    public void TimerCallbackLogsThrowingSubscriberWithoutThrowing()
    {
        var previous = CaptureLog.ErrorSink;
        var sink = new TestErrorSink();
        try
        {
            CaptureLog.ErrorSink = sink;
            using var center = new AlertCenter();
            var now = DateTimeOffset.UtcNow;
            var alert = center.Raise(Opp("throwing-item", profit: 100), now);
            // Already elapsed so the tick's expiry pass fires Changed via the seam.
            center.Snooze(alert.Id, now.AddMilliseconds(-1));

            var calls = 0;
            center.Changed += (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("subscriber exploded");
            };

            center.OnSnoozeTimerTick(); // must not propagate the subscriber's exception

            Assert.Equal(1, calls);
            Assert.True(sink.HasErrorFrom("AlertCenter"));
        }
        finally
        {
            CaptureLog.ErrorSink = previous;
        }
    }
}
