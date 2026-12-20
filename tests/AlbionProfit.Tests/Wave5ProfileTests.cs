using System.Collections.Concurrent;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Findings 2 and 3: the Island/Transport edits and the capture handlers mutate the live
/// profile under ProfileStateAccess and persist a detached snapshot under one save gate.
/// A whole-row snapshot taken at T1 must not overwrite a UI TierCaps/Spec save at T2.
/// The view models come from the WPF service locator, so their wiring is source-asserted
/// like Wave4ProfileViewsTests; the gate semantics are exercised directly.
/// </summary>
public sealed class Wave5ProfileTests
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
    public void IslandPersistsDetachedSnapshotThroughProfileStateAccess()
    {
        var persist = Body(Source("ViewModels", "IslandViewModel.cs"),
            "private async void PersistProfileValue", 1000);
        Assert.Contains("if (_refreshingProfile) return;", persist);
        Assert.Contains("AppServices.ActiveCharacter", persist);
        Assert.Contains("ProfileStateAccess.SerializeSaveAsync", persist);
        Assert.Contains("ProfileStateAccess.SnapshotAfter(profile, () => apply(profile))", persist);
        Assert.Contains("AppServices.Profiles.SaveCharacterAsync(snapshot)", persist);
        Assert.DoesNotContain("apply(profile);", persist);
        Assert.DoesNotContain("SaveCharacterAsync(profile)", persist);
        Assert.Contains("CaptureLog.WriteError(typeof(IslandViewModel), exception)", persist);
    }

    [Fact]
    public void TransportPersistsDetachedSnapshotThroughProfileStateAccess()
    {
        var persist = Body(Source("ViewModels", "TransportViewModel.cs"),
            "private async void PersistProfileValue", 1000);
        Assert.Contains("if (_refreshingProfile) return;", persist);
        Assert.Contains("AppServices.ActiveCharacter", persist);
        Assert.Contains("ProfileStateAccess.SerializeSaveAsync", persist);
        Assert.Contains("ProfileStateAccess.SnapshotAfter(profile, () => apply(profile))", persist);
        Assert.Contains("AppServices.Profiles.SaveCharacterAsync(snapshot)", persist);
        Assert.DoesNotContain("apply(profile);", persist);
        Assert.DoesNotContain("SaveCharacterAsync(profile)", persist);
        Assert.Contains("CaptureLog.WriteError(typeof(TransportViewModel), exception)", persist);
    }

    [Fact]
    public void CaptureHandlersAndProfileSaveRunUnderTheSerializedGate()
    {
        var storage = Source("Capture", "HistoryHandlers.cs");
        var wallet = Source("Capture", "CaptureHandlers.cs");
        var profile = Source("Profile", "ProfileViewModel.cs");

        Assert.Contains("ProfileStateAccess.SerializeSaveAsync", storage);
        Assert.Contains("ProfileStateAccess.UpdateAndSnapshot", storage);
        Assert.Contains("ProfileStateAccess.SerializeSaveAsync", wallet);
        Assert.Contains("ProfileStateAccess.UpdateAndSnapshot", wallet);
        Assert.Contains("ProfileStateAccess.SerializeSaveAsync", profile);
        Assert.Contains("ProfileStateAccess.SnapshotAfter", profile);
    }

    [Fact]
    public async Task SerializedSavesPreventStaleSnapshotFromClobberingConcurrentSave()
    {
        var character = new CharacterProfile
        {
            Name = "Alice",
            TierCaps = new Dictionary<string, int>(StringComparer.Ordinal) { ["weapons"] = 2 },
            SpecLevels = new Dictionary<string, int>(StringComparer.Ordinal),
            MaterialsOnHand = new Dictionary<string, long>(StringComparer.Ordinal)
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new ConcurrentQueue<CharacterProfile>();

        // The UI TierCaps/Spec edit starts first and pauses inside its save.
        var ui = Task.Run(async () =>
        {
            await ProfileStateAccess.SerializeSaveAsync(async () =>
            {
                var snapshot = ProfileStateAccess.SnapshotAfter(character, () =>
                {
                    character.TierCaps["weapons"] = 8;
                    character.SpecLevels["weapons"] = 5;
                });
                saved.Enqueue(snapshot);
                entered.TrySetResult();
                await release.Task;
            });
        });

        await entered.Task; // the UI save holds the gate, paused mid-save

        // A capture storage save cannot snapshot or write until the UI save finishes.
        var storage = Task.Run(async () =>
        {
            await ProfileStateAccess.SerializeSaveAsync(async () =>
            {
                var snapshot = ProfileStateAccess.SnapshotAfter(character, () =>
                    character.MaterialsOnHand["T4_WOOD"] = 7);
                saved.Enqueue(snapshot);
                await Task.CompletedTask;
            });
        });

        await Task.Delay(50);
        Assert.Single(saved); // storage is still queued on the gate

        release.TrySetResult();
        await Task.WhenAll(ui, storage);

        // The last whole-row save carries both subsystems' edits, never a stale T1 row.
        var last = saved.Last();
        Assert.Equal(8, last.TierCaps["weapons"]);
        Assert.Equal(5, last.SpecLevels["weapons"]);
        Assert.Equal(7, last.MaterialsOnHand["T4_WOOD"]);
    }

    [Fact]
    public async Task SerializedSaveHandsDelegateADetachedSnapshot()
    {
        var character = new CharacterProfile
        {
            Name = "Alice",
            MaterialsOnHand = new Dictionary<string, long>(StringComparer.Ordinal)
        };
        CharacterProfile? persisted = null;
        await ProfileStateAccess.SerializeSaveAsync(async () =>
        {
            var snapshot = ProfileStateAccess.SnapshotAfter(character, () =>
                character.MaterialsOnHand["T4_WOOD"] = 3);
            persisted = snapshot;
            await Task.CompletedTask;
        });
        Assert.NotNull(persisted);
        Assert.Equal(3, persisted!.MaterialsOnHand["T4_WOOD"]);
        persisted.MaterialsOnHand["T4_WOOD"] = 99;
        Assert.Equal(3, character.MaterialsOnHand["T4_WOOD"]);
    }

    [Fact]
    public async Task SerializeSaveAsyncReleasesGateAfterAFailedSave()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProfileStateAccess.SerializeSaveAsync(() => throw new InvalidOperationException("boom")));
        var ran = false;
        await ProfileStateAccess.SerializeSaveAsync(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        Assert.True(ran, "a failed save must not wedge the gate for later saves");
    }
}
