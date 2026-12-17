using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class RateLimiterTests
{
    [Fact]
    public async Task MinuteBudgetBlocksThe101StRequestUntilRefill()
    {
        var time = new FakeTimeSource();
        var limiter = new AodpRateLimiter(time);

        for (var i = 0; i < 100; i++) await limiter.AcquireAsync();

        var blocked = limiter.AcquireAsync();
        Assert.False(blocked.IsCompleted);
        time.Advance(TimeSpan.FromMinutes(1));
        await blocked;
    }

    [Fact]
    public async Task FiveMinuteBudgetBlocksBeyondTheMinuteBucket()
    {
        var time = new FakeTimeSource();
        var limiter = new AodpRateLimiter(time, requestsPerMinute: 1000, requestsPerFiveMinutes: 3);

        for (var i = 0; i < 3; i++) await limiter.AcquireAsync();

        var blocked = limiter.AcquireAsync();
        Assert.False(blocked.IsCompleted);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(blocked.IsCompleted);
        time.Advance(TimeSpan.FromMinutes(4));
        await blocked;
    }

    [Fact]
    public async Task RateLimitPauseOutlivesBucketRefill()
    {
        var time = new FakeTimeSource();
        var limiter = new AodpRateLimiter(time, requestsPerMinute: 1000, requestsPerFiveMinutes: 100);
        await limiter.AcquireAsync();
        limiter.Pause(TimeSpan.FromSeconds(10));

        var blocked = limiter.AcquireAsync();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(blocked.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(9));
        await blocked;
    }
}
