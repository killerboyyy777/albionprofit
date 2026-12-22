using AlbionProfit.App.Services;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class NpcapDetectorTests
{
    private const string PrimaryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Npcap";
    private const string WowKey = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Npcap";
    private const string PrimaryInstKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NpcapInst";
    private const string WowInstKey = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\NpcapInst";

    [Fact]
    public void DetectsNpcapInEitherUninstallKey()
    {
        Assert.True(NpcapDetector.IsInstalled(path => path == PrimaryKey ? "Npcap 1.90" : null));
        Assert.True(NpcapDetector.IsInstalled(path => path == WowKey ? "Npcap 1.90" : null));
        Assert.True(NpcapDetector.IsInstalled(path => path == PrimaryInstKey ? "Npcap" : null));
        Assert.True(NpcapDetector.IsInstalled(path => path == WowInstKey ? "Npcap" : null));
    }

    [Fact]
    public void AllUninstallKeysAreProbed()
    {
        var probed = new System.Collections.Generic.List<string>();
        NpcapDetector.IsInstalled(path => { probed.Add(path); return null; });
        Assert.Equal([PrimaryKey, PrimaryInstKey, WowKey, WowInstKey], probed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyOrBlankDisplayNameIsNotInstalled(string? name) =>
        Assert.False(NpcapDetector.IsInstalled(_ => name));

    [Fact]
    public void MissingRegistryValueIsNotInstalled() =>
        Assert.False(NpcapDetector.IsInstalled(_ => null));

    [Fact]
    public void DescribePointsToOfficialPageWhenMissing()
    {
        var text = NpcapDetector.Describe(_ => null);
        Assert.Contains(NpcapDetector.OfficialPage, text);
        Assert.Contains("not detected", text, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DescribeSaysNoAdminNeededWhenPresent() =>
        Assert.Contains("without admin", NpcapDetector.Describe(_ => "Npcap 1.90"));

    [Fact]
    public void NullProbeIsRejected() =>
        Assert.Throws<System.ArgumentNullException>(() => NpcapDetector.IsInstalled(null!));
}
