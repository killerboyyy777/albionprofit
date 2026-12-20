using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Finding 17: the Transport and Island views take their editable inputs from the
/// active character. They must follow Profile-tab saves as well as character switches,
/// and edits typed into those views must be written back to the character and persisted
/// instead of being discarded on the next switch. These view models are built from the
/// WPF service locator, so the wiring is asserted against source like Wave3CharSwitchTests.
/// </summary>
public sealed class Wave4ProfileViewsTests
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

    private static string Source(string fileName) =>
        File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App", "ViewModels", fileName));

    private static string Body(string source, string signature, int length)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start > 0, $"missing {signature}");
        return source.Substring(start, Math.Min(length, source.Length - start));
    }

    [Fact]
    public void TransportRefreshesCapsOnProfileSaveAndPersistsEdits()
    {
        var source = Source("TransportViewModel.cs");

        // Both session events marshal the same refresh; the existing switch wiring stays.
        Assert.Contains(
            "AppServices.Sessions.CharacterSwitched += (_, _) => UiDispatch.BeginInvoke(RefreshProfileValues);",
            source);
        Assert.Contains(
            "AppServices.Sessions.CharacterUpdated += (_, _) => UiDispatch.BeginInvoke(RefreshProfileValues);",
            source);

        // Re-reading the profile must not look like a user edit.
        Assert.Contains("_refreshingProfile = true;", source);
        Assert.Contains("_refreshingProfile = false;", source);

        var carryWeight = Body(source, "public double CarryWeight", 260);
        Assert.Contains("PersistProfileValue(profile => profile.CarryWeight = value);", carryWeight);
        var budget = Body(source, "public double Budget", 250);
        Assert.Contains("PersistProfileValue(profile => profile.Budget = value);", budget);

        var persist = Body(source, "private async void PersistProfileValue", 900);
        Assert.Contains("if (_refreshingProfile) return;", persist);
        Assert.Contains("AppServices.ActiveCharacter", persist);
        Assert.Contains("ProfileStateAccess.SnapshotAfter(profile, () => apply(profile))", persist);
        Assert.Contains("AppServices.Profiles.SaveCharacterAsync(snapshot)", persist);
        Assert.Contains("CaptureLog.WriteError(typeof(TransportViewModel), exception)", persist);

        // Calculation still reads the same editable properties.
        var calculate = Body(source, "private async Task CalculateAsync()", 2200);
        Assert.Contains("CarryWeight, Budget", calculate);
    }

    [Fact]
    public void IslandRefreshesInputsOnProfileSaveAndPersistsEdits()
    {
        var source = Source("IslandViewModel.cs");

        Assert.Contains(
            "AppServices.Sessions.CharacterSwitched += (_, _) => UiDispatch.BeginInvoke(RefreshProfileValues);",
            source);
        Assert.Contains(
            "AppServices.Sessions.CharacterUpdated += (_, _) => UiDispatch.BeginInvoke(RefreshProfileValues);",
            source);

        Assert.Contains("_refreshingProfile = true;", source);
        Assert.Contains("_refreshingProfile = false;", source);

        var plots = Body(source, "public int Plots", 240);
        Assert.Contains("PersistProfileValue(profile => profile.IslandSize = value);", plots);
        var focus = Body(source, "public int FocusPool", 240);
        Assert.Contains("PersistProfileValue(profile => profile.FocusPool = value);", focus);
        var farming = Body(source, "public int FarmingSpec", 420);
        Assert.Contains("PersistProfileValue(profile =>", farming);
        Assert.Contains("profile.SpecLevels[\"island\"] = value;", farming);
        Assert.Contains("profile.SpecLevels.Remove(\"island\");", farming);

        var persist = Body(source, "private async void PersistProfileValue", 900);
        Assert.Contains("if (_refreshingProfile) return;", persist);
        Assert.Contains("AppServices.ActiveCharacter", persist);
        Assert.Contains("ProfileStateAccess.SnapshotAfter(profile, () => apply(profile))", persist);
        Assert.Contains("AppServices.Profiles.SaveCharacterAsync(snapshot)", persist);
        Assert.Contains("CaptureLog.WriteError(typeof(IslandViewModel), exception)", persist);

        // Calculation still reads the same editable properties.
        var calculate = Body(source, "private async Task CalculateAsync()", 900);
        Assert.Contains("FarmingSpec, Plots, FocusPool, prices", calculate);
    }
}
