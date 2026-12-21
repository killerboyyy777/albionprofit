using System.Runtime.CompilerServices;

using AlbionProfit.App.Journal;
using AlbionProfit.App.ViewModels;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Regression tests for the wave-5 journal refresh and import-cancellation findings.</summary>
public sealed class Wave5JournalTests
{
    private const string Header =
        "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";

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

    private static string Row(string group, int minute, string realized) =>
        string.Join(",", group, $"2026-12-20T12:{minute:00}:00.000Z", "Alice", "s1", "trade",
            "T4_CLOTH", "1", realized, "0", $"note-{group}-{minute}");

    private static string[] Legs(string group, int legs, string realized) =>
        Enumerable.Range(0, legs).Select(minute => Row(group, minute, realized)).ToArray();

    private static string WriteCsv(IEnumerable<string> lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-wave5-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    /// <summary>Uses the after-leg seam to cancel exactly after the first committed leg of a group.</summary>
    private static Task<int> ImportCancellingAfterFirstLeg(JournalService service, string path,
        CancellationTokenSource cts, string group)
    {
        var cancelled = false;
        return service.ImportCsvAsync(path, leg =>
        {
            if (cancelled || !string.Equals(leg, group, StringComparison.Ordinal)) return;
            cancelled = true;
            cts.Cancel();
        }, cts.Token);
    }

    // ---- Finding 9: refresh sequencing ----

    [Fact]
    public void RefreshQueryCapturesGenerationAndLimit()
    {
        // Only the generation/limit helpers are under test; an uninitialized instance
        // avoids dragging AppServices and the WPF dispatcher into a headless test.
        var vm = (JournalViewModel)RuntimeHelpers.GetUninitializedObject(typeof(JournalViewModel));
        var first = vm.BeginRefresh(JournalViewModel.PageSize);
        var second = vm.BeginRefresh(JournalViewModel.PageSize * 3);

        Assert.False(vm.IsCurrentRefresh(first, CancellationToken.None));
        Assert.True(vm.IsCurrentRefresh(second, CancellationToken.None));

        // A stale 500-row result still means "more" against the 500-row limit it queried.
        Assert.True(first.HasMore(JournalViewModel.PageSize));
        // The same result against the new 1500-row limit must not leave HasMore stuck on.
        Assert.False(second.HasMore(JournalViewModel.PageSize));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.False(vm.IsCurrentRefresh(second, cts.Token));
    }

    [Fact]
    public void RefreshApplyUsesTheCapturedQueryNotTheLiveLimit()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot, "src", "AlbionProfit.App",
            "ViewModels", "JournalViewModel.cs"));
        Assert.Contains("var query = BeginRefresh(VisibleLimit);", source);
        Assert.Contains("LoadPageAsync(AppServices.JournalService, filter, query.Limit, cancellationToken)", source);
        Assert.Contains("if (!IsCurrentRefresh(query, cancellationToken)) return;", source);
        Assert.Contains("HasMore = query.HasMore(rows.Count);", source);
        Assert.DoesNotContain("HasMore = rows.Count >= VisibleLimit;", source);
    }

    // ---- Finding 10: cancelled import leaves no half-written group ----

    [Fact]
    public async Task CancelAfterFirstLegRollsBackGroupAndRetryCompletesIt()
    {
        var path = WriteCsv(new[] { Header }
            .Concat(Legs("g1", 4, "10"))
            .Concat(Legs("g2", 4, "20")));
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            using var cts = new CancellationTokenSource();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => ImportCancellingAfterFirstLeg(service, path, cts, "g1"));

            // Cancellation after one leg must not leave a group the retry would skip.
            Assert.False(await store.HasGroupAsync("g1"));
            Assert.False(await store.HasGroupAsync("g2"));
            Assert.Equal(0, (await service.SummaryAsync(new JournalFilter())).Count);

            Assert.Equal(8, await service.ImportCsvAsync(path));
            var rows = await service.QueryAsync(new JournalFilter());
            Assert.Equal(8, rows.Count);
            Assert.Equal(4, rows.Count(row => row.GroupId == "g1"));
            Assert.Equal(4, rows.Count(row => row.GroupId == "g2"));
            Assert.Equal(120d, (await service.SummaryAsync(new JournalFilter())).Realized, 6);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CancelledImportRollsBackOnlyGroupsItTouched()
    {
        var path = WriteCsv(new[] { Header, Row("existing", 0, "5") }
            .Concat(Legs("fresh", 4, "7")));
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            // Match the CSV leg exactly so the group is genuinely complete and skipped.
            await service.AddAsync(new JournalEntryInput("trade",
                new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero), "Alice", "s1",
                "T4_CLOTH", 1, 5, 0, $"note-existing-{0}", "existing"));

            using var cts = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => ImportCancellingAfterFirstLeg(service, path, cts, "fresh"));

            Assert.True(await store.HasGroupAsync("existing"));
            Assert.False(await store.HasGroupAsync("fresh"));
            Assert.Equal(1, (await service.SummaryAsync(new JournalFilter())).Count);

            Assert.Equal(4, await service.ImportCsvAsync(path)); // 'existing' is skipped as a unit
            Assert.Equal(5, (await service.QueryAsync(new JournalFilter())).Count);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
