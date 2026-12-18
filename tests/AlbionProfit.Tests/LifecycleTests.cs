using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class LifecycleTests
{
    [Fact]
    public async Task DefaultsAreAllOffAndCloseRequiresStartWithGame()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-lifecycle-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new LifecycleSettingsStore(path);
            var defaults = await store.LoadAsync();
            Assert.False(defaults.StartWithGame);
            Assert.False(defaults.CloseWithGame);
            Assert.False(defaults.StartAtLogin);

            await store.SaveAsync(new LifecycleSettings
            {
                StartWithGame = false, CloseWithGame = true, StartAtLogin = true
            });
            var saved = await store.LoadAsync();
            Assert.False(saved.CloseWithGame); // cannot close with game unless starting with it
            Assert.True(saved.StartAtLogin);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task WatcherStartsAndStopsOnlyWhenOptedIn()
    {
        var running = false;
        var started = 0;
        var stopped = 0;
        var settings = new LifecycleSettings { StartWithGame = true, CloseWithGame = true };
        using var watcher = new GameLifecycleWatcher(
            () => running, () => settings, () => started++,
            () => { stopped++; return Task.CompletedTask; });

        await watcher.CheckAsync();
        running = true;
        await watcher.CheckAsync();
        await watcher.CheckAsync();
        Assert.Equal(1, started);
        Assert.True(watcher.IsGameRunning);

        running = false;
        await watcher.CheckAsync();
        Assert.Equal(1, stopped);
        Assert.False(watcher.IsGameRunning);
    }

    [Fact]
    public async Task WatcherIsInertWhenAutoStartIsOff()
    {
        var running = false;
        var started = 0;
        var stopped = 0;
        var settings = new LifecycleSettings();
        using var watcher = new GameLifecycleWatcher(
            () => running, () => settings, () => started++,
            () => { stopped++; return Task.CompletedTask; });

        running = true;
        await watcher.CheckAsync();
        running = false;
        await watcher.CheckAsync();

        Assert.Equal(0, started);
        Assert.Equal(0, stopped);
    }
}
