using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class StartupOrderTests
{
    [Fact]
    public async Task ProfileStateSuppliesTheAccountServerBeforeOtherStoresUseIt()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            // Matches InitializeAsync: profile state is loaded first, then per-account settings.
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            var state = await profiles.LoadStateAsync();
            Assert.Equal("europe", state.Account.Server);
            Assert.False(state.Account.Premium);

            await using var settingsStore = new AlertSettingsStore(Path.Combine(root, "alerts.db"));
            var settings = await settingsStore.LoadAsync(state.Account.Server);
            Assert.Equal(60, settings.ScanIntervalSeconds);

            settings.MinProfit = 2500;
            await settingsStore.SaveAsync(state.Account.Server, settings);
            Assert.Equal(2500, (await settingsStore.LoadAsync("europe")).MinProfit);
            Assert.Equal(1000, (await settingsStore.LoadAsync("asia")).MinProfit);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FreshJournalAndProfileDefaultsHaveNoPremiumAndNoEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var summary = await new JournalService(journal).SummaryAsync(new JournalFilter());
            Assert.Equal(0, summary.Count);
            Assert.Equal(0, summary.Realized);
            Assert.Equal(0, summary.Projected);

            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            var state = await profiles.LoadStateAsync();
            Assert.Equal("europe", state.Account.Server);
            Assert.False(state.Account.Premium);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
