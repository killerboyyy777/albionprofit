using AlbionProfit.App.ViewModels;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class BugAuditRound10Tests
{
    [Fact]
    public void ModuleItemFallbackAutomationNameIsTheTitle() =>
        Assert.Equal("Flipper", new ModuleItem { Title = "Flipper" }.ToString());
}
