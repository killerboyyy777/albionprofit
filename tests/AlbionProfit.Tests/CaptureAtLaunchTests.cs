using AlbionProfit.App.Capture;
using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class CaptureAtLaunchTests
{
    [Fact]
    public void CaptureAtLaunchDefaultsOn() => Assert.True(new CaptureSettings().StartCapture);

    [Fact]
    public async Task CaptureAtLaunchSettingPersists()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-capture-setting-{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = new CaptureSettingsStore(path))
                await store.SaveAsync(new CaptureSettings { StartCapture = false });
            await using (var store = new CaptureSettingsStore(path))
                Assert.False((await store.LoadAsync()).StartCapture);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingBackendIsNonFatalAndExplained()
    {
        using var bus = new EventBus();
        using var host = new CaptureHost(bus, new CaptureReceiver(bus)); // no factories registered
        var auto = new CaptureAutoStart(host);

        var started = auto.TryStart(true);

        Assert.False(started);
        Assert.False(host.IsRunning);
        Assert.Contains("unavailable", auto.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ManualStopSuppressesAutoRestartUntilManuallyStarted()
    {
        using var bus = new EventBus();
        using var host = new CaptureHost(bus, new CaptureReceiver(bus));
        host.RegisterProvider(CaptureProviderKind.Npcap, () => new FakePacketProvider());
        var auto = new CaptureAutoStart(host);

        Assert.True(auto.TryStart(true));
        auto.ManualStop();
        Assert.False(host.IsRunning);
        Assert.False(auto.TryStart(true)); // another launch/watcher tick must not restart it
        Assert.Contains("manually", auto.Status, StringComparison.OrdinalIgnoreCase);

        Assert.True(auto.ManualStart()); // explicit user action clears the suppression
        Assert.True(host.IsRunning);
    }
}
