using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services.AodpUpload;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Batch 3 findings 15, 19, 20, 21 and 22. Each test locks one fix without
/// editing files outside the batch owner set.
///
/// Finding 22 measurement note. A standalone WPF harness rebuilt the JournalView
/// DataGrid column set with a fresh process per run (Application.Resources merged
/// from the app's Colors, Converters and Controls dictionaries), added 100 rows in
/// one batch and forced a layout with UpdateLayout. The harness reproduced the
/// reported gap: first layout 368-441 ms, later layouts 0.1-0.3 ms, row adds
/// 1-3 ms. Median of five fresh-process runs: baseline 441 ms; explicit recycling
/// 395 ms; fixed row/header heights 377 ms; recycling plus fixed heights 293 ms;
/// recycling, heights and a fixed Notes width 284 ms; warming the empty grid
/// 376 ms; pre-realising one row 366 ms; no virtualization 888 ms. No row, column,
/// binding, sort, selection or paging feature was removed to get the kept win.
/// </summary>
public sealed class Batch3InfraTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlbionProfit.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("Repo root not found.");
        }
    }

    private static string Read(string relativePath) => File.ReadAllText(Path.Combine(RepoRoot, relativePath));

    private static string Source(params string[] parts) =>
        Read(Path.Combine(new[] { "src", "AlbionProfit.App" }.Concat(parts).ToArray()));

    // ---- Finding 15: wallet capture writes a balance fact, not a P&L entry ----

    [Fact]
    public async Task WalletCaptureUpdatesBalanceAndWritesZeroProfitBalanceFact()
    {
        var source = Source("Capture", "CaptureHandlers.cs");
        Assert.Contains("\"SILVER\", 1, 0, 0,", source);

        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-batch3-wallet-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice", WalletSilver = 1000 });
            await using var journal = new JournalStore(":memory:");
            var state = await profiles.LoadStateAsync();
            var profileVm = new ProfileViewModel(profiles, state);
            using var tracker = new CharacterSessionTracker(profiles, profileVm, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");
            var handler = new WalletHandler(profiles, state, new JournalService(journal), tracker);

            await handler.HandleAsync(new WalletChangedEvent("Alice", 1500, Now));

            Assert.Equal(1500, state.Characters.Single(c => c.Name == "Alice").WalletSilver);
            Assert.Equal(1500, (await profiles.LoadStateAsync()).Active!.WalletSilver);
            var entry = Assert.Single(await journal.QueryDetailedAsync(kind: "Wallet"));
            Assert.Equal("SILVER", entry.ItemId);
            Assert.Equal(0, entry.RealizedSilver);
            Assert.Equal(0, entry.ProjectedSilver);
            Assert.Contains("balance=1500", entry.Notes);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // ---- Finding 19: the shared RebuildCommitHook tests are serialized ----

    [Fact]
    public void RebuildCommitHookTestsAreSerializedAtCollectionLevel()
    {
        var source = Read(Path.Combine("tests", "AlbionProfit.Tests", "PerfJournalTests.cs"));
        Assert.Contains("[CollectionDefinition(\"RebuildCommitHook\", DisableParallelization = true)]", source);
        Assert.Contains("[Collection(\"RebuildCommitHook\")]", source);
        Assert.Contains("public sealed class PerfJournalTests", source);
        // The test still restores the static seam in every exit path.
        Assert.Contains("JournalStore.RebuildCommitHook = priorHook;", source);
    }

    // ---- Finding 20: pasture growth wording matches the sourced model ----

    [Fact]
    public void PastureGrowthWordingMatchesSourcedConstants()
    {
        var agents = Read("AGENTS.md");
        var line = Assert.Single(agents.Split('\n'),
            l => l.Contains("Pastures sell", StringComparison.Ordinal));
        Assert.Contains("Every farm animal grows in a fixed 44 h, or 22 h with Premium.", line);
        Assert.Contains("Only horses and oxen scale by tier, at 44/92/140/188/236/284 h from T3 to T8, halved with Premium.", line);
        Assert.DoesNotContain("per-tier growth hours", line);
        foreach (var mark in new[] { "—", "–", "\u201c", "\u201d" })
            Assert.DoesNotContain(mark, line);

        var sourced = Read(Path.Combine("docs", "research", "sourced-constants.md"));
        Assert.Contains("Every farm animal T3 to T8 grows in 44 h, 22 h with Premium.", sourced);
        Assert.Contains("T3 44 h, T4 92 h, T5 140 h, T6 188 h, T7 236 h, T8 284 h", sourced);
    }

    // ---- Finding 21: the byte cap is an ingest policy, not an upstream type claim ----

    [Fact]
    public void AodpEnchantmentCommentStatesDefensiveIngestPolicy()
    {
        var source = Source("Services", "AodpUpload", "AodpItemId.cs");
        Assert.Contains("The official client declares EnchantmentLevel", source);
        Assert.Contains("as an int.", source);
        Assert.Contains("We still reject levels above byte.MaxValue", source);
        Assert.DoesNotContain("The official EnchantmentLevel field is a byte", source);

        Assert.True(AodpItemId.IsValidLevel(2));
        Assert.False(AodpItemId.IsValidLevel(300));
    }

    // ---- Finding 22: the DataGrid keeps recycling and fixed layout sizes ----

    [Fact]
    public void JournalGridKeepsRecyclingAndFixedHeightsWithAllColumns()
    {
        var xaml = Source("Views", "JournalView.xaml");
        Assert.Contains("EnableRowVirtualization=\"True\"", xaml);
        Assert.Contains("VirtualizingPanel.VirtualizationMode=\"Recycling\"", xaml);
        Assert.Contains("RowHeight=\"24\"", xaml);
        Assert.Contains("ColumnHeaderHeight=\"26\"", xaml);
        Assert.Contains("ItemsSource=\"{Binding RowsView}\"", xaml);
        Assert.Contains("CanUserSortColumns=\"True\"", xaml);
        Assert.Contains("Width=\"*\"", xaml); // Notes still stretches; no feature dropped.
        foreach (var header in new[] { "When", "Character", "Kind", "Item", "Qty", "Realized", "Projected", "Notes" })
            Assert.Contains($"Header=\"{header}\"", xaml);

        var vm = Source("ViewModels", "JournalViewModel.cs");
        Assert.Contains("Finding 22:", vm);
        Assert.Contains("441 ms", vm);
        Assert.Contains("293 ms", vm);
    }
}
