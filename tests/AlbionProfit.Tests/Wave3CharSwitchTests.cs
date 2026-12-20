using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Character-switch hardening: a refused detection must not lock the header, and the
/// per-character inputs behind Transport/Island/Craft must follow the active character.
/// View-model wiring is checked against source because these singletons need the full
/// WPF service locator to be constructed.
/// </summary>
public sealed class Wave3CharSwitchTests
{
    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            if (dir is null) throw new DirectoryNotFoundException("Repo root not found.");
            return dir.FullName;
        }
    }

    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot, "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    private static string Body(string source, string signature, int length)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start > 0, $"missing {signature}");
        return source.Substring(start, Math.Min(length, source.Length - start));
    }

    [Fact]
    public async Task UnknownDetectedCharacterLeavesManualSwitchingPossible()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-charswitch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            var state = await profiles.LoadStateAsync();
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });

            await tracker.StartWithCharacterAsync("Alice");
            Assert.Equal("Alice", tracker.CurrentCharacter);

            // "Ghost" is not in the profile: SwitchAsync refuses it without moving identity.
            await tracker.DetectedChangeAsync("Ghost");
            Assert.Equal("Alice", tracker.CurrentCharacter);
            Assert.False(tracker.IsCaptureActive);
            Assert.Equal("Alice", (await profiles.LoadStateAsync()).Active?.Name);

            // The regression: the refused detection used to leave manual switching locked.
            await tracker.ManualSwitchAsync("Bob");
            Assert.Equal("Bob", tracker.CurrentCharacter);
            Assert.Equal("Bob", (await profiles.LoadStateAsync()).Active?.Name);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SuccessfulDetectedCharacterStillLocksManualSwitching()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-charswitch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            var state = await profiles.LoadStateAsync();
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            var viewModel = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });

            await tracker.StartWithCharacterAsync("Alice");
            await tracker.DetectedChangeAsync("Bob");

            Assert.Equal("Bob", tracker.CurrentCharacter);
            Assert.True(tracker.IsCaptureActive);
            // A real detection still wins over a manual pin.
            await tracker.ManualSwitchAsync("Alice");
            Assert.Equal("Bob", tracker.CurrentCharacter);
            Assert.Equal("Bob", (await profiles.LoadStateAsync()).Active?.Name);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TransportRefreshesCarryWeightAndBudgetOnCharacterSwitch()
    {
        var source = Source("ViewModels", "TransportViewModel.cs");
        const string wiring = "AppServices.Sessions.CharacterSwitched += (_, _) => UiDispatch.BeginInvoke(RefreshProfileValues);";
        Assert.Contains(wiring, source);

        var refresh = Body(source, "private void RefreshProfileValues()", 400);
        Assert.Contains("AppServices.ActiveCharacter", refresh);
        Assert.Contains("profile.CarryWeight", refresh);
        Assert.Contains("profile.Budget", refresh);

        var ctorStart = source.IndexOf("public TransportViewModel()", StringComparison.Ordinal);
        Assert.True(ctorStart > 0);
        var call = source.IndexOf("RefreshProfileValues();", ctorStart, StringComparison.Ordinal);
        Assert.True(call > ctorStart, "constructor must seed the caps from the initial character");
    }

    [Fact]
    public void IslandRefreshesPlotsFocusAndFarmingSpecOnCharacterSwitch()
    {
        var source = Source("ViewModels", "IslandViewModel.cs");
        const string wiring = "AppServices.Sessions.CharacterSwitched += (_, _) => UiDispatch.BeginInvoke(RefreshProfileValues);";
        Assert.Contains(wiring, source);

        var refresh = Body(source, "private void RefreshProfileValues()", 500);
        Assert.Contains("AppServices.ActiveCharacter", refresh);
        Assert.Contains("profile?.IslandSize", refresh);
        Assert.Contains("profile?.FocusPool", refresh);
        Assert.Contains("SpecLevels.GetValueOrDefault(\"island\"", refresh);

        var ctorStart = source.IndexOf("public IslandViewModel()", StringComparison.Ordinal);
        Assert.True(ctorStart > 0);
        var call = source.IndexOf("RefreshProfileValues();", ctorStart, StringComparison.Ordinal);
        Assert.True(call > ctorStart, "constructor must seed the island inputs from the initial character");
    }

    [Fact]
    public void CraftRecomputesDailyBonusOnEveryCalculation()
    {
        var source = Source("ViewModels", "CraftViewModel.cs");
        Assert.Contains("AppServices.Sessions.CharacterSwitched +=", source);

        var helper = Body(source, "private void RefreshDailyBonus()", 200);
        Assert.Contains("DailyBonus.Auto(DateTimeOffset.UtcNow)", helper);

        // The value must be refreshed inside the calculation, not only at start-up.
        var calc = Body(source, "private async Task CalculateAsync()", 600);
        Assert.Contains("RefreshDailyBonus();", calc);

        var ctor = Body(source, "public CraftViewModel(bool refining)", 400);
        Assert.Contains("RefreshDailyBonus();", ctor);
        Assert.DoesNotContain("_dailyBonus = AlbionProfit.App.Calc.DailyBonus.Auto", ctor);
    }

    [Fact]
    public void HeaderSwitchCallersDoNotSelectOrPersistARefusedSwitch()
    {
        var profile = Source("Profile", "ProfileViewModel.cs");
        var switchBody = Body(profile, "public async Task SwitchAsync(string name)", 900);
        Assert.Contains("Sessions.CurrentCharacter", switchBody);
        Assert.True(switchBody.IndexOf("Sessions.CurrentCharacter", StringComparison.Ordinal)
                    < switchBody.IndexOf("_store.SetActiveAsync", StringComparison.Ordinal),
            "the profile must not be persisted for a refused switch");
        Assert.True(switchBody.IndexOf("return;", StringComparison.Ordinal) > 0);

        var main = Source("ViewModels", "MainWindowViewModel.cs");
        var apply = Body(main, "private async Task ApplyManualCharacterSwitchAsync", 1100);
        Assert.Contains("Sessions.CurrentCharacter", apply);
        Assert.True(apply.IndexOf("Sessions.CurrentCharacter", StringComparison.Ordinal)
                    < apply.IndexOf("_activeCharacter = requested", StringComparison.Ordinal),
            "the header must not select a refused switch");
    }
}
