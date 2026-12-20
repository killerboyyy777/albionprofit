using AlbionProfit.App.Journal;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class CodebaseDesignTests
{
    [Fact]
    public void ModuleCatalogListsEveryModuleOnceInShellOrder()
    {
        var modules = ModuleCatalog.GetModules();
        Assert.Equal(21, modules.Count);
        Assert.Equal("Alerts", modules[0].Title);
        Assert.Equal("Settings", modules[^1].Title);
        Assert.Equal(21, modules.Select(m => m.Title).Distinct().Count());
        Assert.All(modules, module =>
        {
            // View models are AppServices statics and are null until the app initializes;
            // the catalog only promises the pairing and a deferred view factory.
            Assert.NotNull(module.ViewFactory);
            Assert.False(string.IsNullOrWhiteSpace(module.Description));
            Assert.False(string.IsNullOrWhiteSpace(module.Glyph));
        });
    }

    [Fact]
    public async Task JournalServiceOwnsSessionWrites()
    {
        await using var store = new JournalStore(":memory:");
        var service = new JournalService(store);
        var started = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

        await service.StartSessionAsync("Alice", "session-1", started);

        Assert.Equal("session-1", await store.GetOpenSessionAsync("Alice"));

        await service.CloseSessionAsync("Alice", "session-1", started.AddHours(1));

        Assert.Null(await store.GetOpenSessionAsync("Alice"));
    }
}
