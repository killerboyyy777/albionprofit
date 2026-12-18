using AlbionProfit.App.Data;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class TokenBucketTests
{
    [Fact]
    public void CapacityTokensAreFreeThenNextCostsAFullPeriodSlice()
    {
        var time = new FakeTimeSource();
        var bucket = new TokenBucket("minute", 3, TimeSpan.FromMinutes(1), time);

        for (var i = 0; i < 3; i++)
        {
            Assert.Null(bucket.GetDelay());
            bucket.TryConsume();
        }

        Assert.Equal(TimeSpan.FromSeconds(20), bucket.GetDelay());
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Null(bucket.GetDelay());
    }

    [Fact]
    public void RefillIsCappedAtCapacity()
    {
        var time = new FakeTimeSource();
        var bucket = new TokenBucket("minute", 3, TimeSpan.FromMinutes(1), time);

        for (var i = 0; i < 3; i++) bucket.TryConsume();
        time.Advance(TimeSpan.FromMinutes(10));

        for (var i = 0; i < 3; i++)
        {
            Assert.Null(bucket.GetDelay());
            bucket.TryConsume();
        }
        Assert.Equal(TimeSpan.FromSeconds(20), bucket.GetDelay());
    }
}

