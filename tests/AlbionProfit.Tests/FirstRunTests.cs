using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class FirstRunTests
{
    [Fact]
    public async Task BootstrapRunsOnceAndDismissMarksFirstRunComplete()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-first-run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var flag = Path.Combine(root, "first-run.flag");
            var calls = 0;
            var service = new FirstRunService(flag, _ =>
            {
                calls++;
                return Task.FromResult(3);
            });

            Assert.True(service.IsFirstRun);
            Assert.Contains("Europe", FirstRunService.Note);
            Assert.Equal(3, await service.BootstrapAsync());
            Assert.Equal(1, calls);
            Assert.False(service.IsFirstRun);
            Assert.Equal(0, await service.BootstrapAsync());
            Assert.Equal(1, calls);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void DismissWithoutBootstrapAlsoMarksComplete()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-first-run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var service = new FirstRunService(Path.Combine(root, "first-run.flag"), _ => Task.FromResult(0));
            Assert.True(service.IsFirstRun);
            service.Dismiss();
            Assert.False(service.IsFirstRun);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
