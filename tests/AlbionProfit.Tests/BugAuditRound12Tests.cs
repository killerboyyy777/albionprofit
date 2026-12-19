using AlbionProfit.App.Calc;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound12Tests
{
    [Fact]
    public async Task BlankPresetNameIsRejected()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-preset-name-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new OptimizerStore(path);
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.SavePresetAsync("  ", new OptimizerWeights()));
            Assert.Empty(await store.ListPresetsAsync());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
