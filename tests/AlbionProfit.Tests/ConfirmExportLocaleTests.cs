using System.Globalization;
using System.Runtime.CompilerServices;

using AlbionProfit.App.Calc;
using AlbionProfit.App.Journal;
using AlbionProfit.App.ViewModels;

using Microsoft.Data.Sqlite;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Confirmation coverage for the export/locale sweep: real session rows in the
/// full backup, consistent invariant display formatting and culture-aware number parsing,
/// and cancellation on the production 50-leg batch path.</summary>
public sealed class ConfirmExportLocaleTests
{
    private const string Header =
        "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";

    private static string Time(int minute) =>
        new DateTimeOffset(2026, 12, 21, 12, minute, 0, TimeSpan.Zero)
            .UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string WriteCsv(IEnumerable<string> lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-confirm-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static string SessionText(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    // Finding 6: the full backup exports the REAL journal_sessions rows, not sessions
    // synthesized from entry timestamps, and import restores them byte-for-byte.
    [Fact]
    public async Task FullExportRestoresRealSessionRowsVerbatim()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"albionprofit-confirm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var sourcePath = Path.Combine(directory, "source.db");
        var destinationPath = Path.Combine(directory, "destination.db");
        var csvPath = Path.Combine(directory, "backup.csv");
        try
        {
            // .fffffff precision (beyond milliseconds), a zero-entry open session, a
            // closed session, and a session whose character differs from its entry's.
            var openStarted = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero).AddTicks(1234567);
            var closedStarted = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero).AddTicks(7654321);
            var closedAt = new DateTimeOffset(2026, 12, 20, 11, 0, 0, TimeSpan.Zero).AddTicks(2223334);
            var entryTime = new DateTimeOffset(2026, 12, 20, 9, 5, 0, TimeSpan.Zero);

            await using (var sourceStore = new JournalStore(sourcePath))
            {
                await sourceStore.StartBucketRebuildAsync();
                var source = new JournalService(sourceStore);
                await source.StartSessionAsync("Alice", "s-open", openStarted);
                await source.StartSessionAsync("Bob", "s-closed", closedStarted);
                await source.CloseSessionAsync("Bob", "s-closed", closedAt);
                await source.StartSessionAsync("Carol", "s-empty", closedStarted); // open, no entries
                await source.AddAsync(new JournalEntryInput(
                    "trade", entryTime, "Dave", "s-open", "T4_CLOTH", 1, 100, 0, "dave", "g1"));

                Assert.Equal(1, await source.ExportFullCsvAsync(csvPath));

                // The filtered export is unchanged: it never appends a session section.
                var filteredPath = Path.Combine(directory, "filtered.csv");
                await source.ExportCsvAsync(filteredPath, new JournalFilter());
                Assert.DoesNotContain("#journal_sessions:", File.ReadAllText(filteredPath), StringComparison.Ordinal);
            }

            var csv = File.ReadAllText(csvPath);
            var openText = SessionText(openStarted);
            var startedText = SessionText(closedStarted);
            var closedText = SessionText(closedAt);
            Assert.Contains($"\"Alice\",\"s-open\",\"{openText}\",\"\"", csv, StringComparison.Ordinal);
            Assert.Contains($"\"Bob\",\"s-closed\",\"{startedText}\",\"{closedText}\"", csv, StringComparison.Ordinal);
            Assert.Contains($"\"Carol\",\"s-empty\",\"{startedText}\",\"\"", csv, StringComparison.Ordinal);
            var sessionSection = csv[(csv.IndexOf("#journal_sessions:", StringComparison.Ordinal)..)];
            Assert.DoesNotContain("Dave", sessionSection, StringComparison.Ordinal); // no synthesized row

            await using (var destinationStore = new JournalStore(destinationPath))
            {
                await destinationStore.StartBucketRebuildAsync();
                var destination = new JournalService(destinationStore);
                var result = await destination.ImportCsvResultAsync(csvPath);
                Assert.Equal(1, result.Imported);
                Assert.Equal(0, result.Skipped);
            }

            using var raw = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = destinationPath, Pooling = false }.ToString());
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText =
                "SELECT character_name, session_id, started_utc, closed_utc FROM journal_sessions " +
                "ORDER BY character_name";
            var restored = new List<(string Character, string Session, string Started, string? Closed)>();
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    restored.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3)));
            Assert.Equal(3, restored.Count); // the zero-entry session survived
            Assert.Contains(("Alice", "s-open", openText, null), restored); // still open, not retention-prunable
            Assert.Contains(("Bob", "s-closed", startedText, closedText), restored);
            Assert.Contains(("Carol", "s-empty", startedText, null), restored);
            Assert.DoesNotContain(restored, row => row.Character == "Dave");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[]
                     {
                         csvPath, sourcePath, destinationPath,
                         sourcePath + "-wal", sourcePath + "-shm",
                         destinationPath + "-wal", destinationPath + "-shm"
                     })
            {
                try { if (File.Exists(path)) File.Delete(path); }
                catch (IOException) { /* best-effort cleanup */ }
            }
            try { Directory.Delete(directory, true); }
            catch (IOException) { /* best-effort cleanup */ }
        }
    }

    // Finding 10: display numbers use one explicit invariant culture, and CSV numbers
    // Import parses the app's own invariant export first, then falls back to the current
    // culture for hand-authored grouped/decimal values.
    [Fact]
    public async Task DisplayNumbersAreInvariantAndImportParsingIsInvariantFirst()
    {
        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        var csvPath = "";
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");

            Assert.Equal("12,345", StorageHistoryViewModel.FormatBalance(12345));
            Assert.Equal("1,234", OptimizerViewModel.FormatSilver(1234.0));
            var viewModel = (OptimizerViewModel)RuntimeHelpers.GetUninitializedObject(typeof(OptimizerViewModel));
            var opportunity = new Opportunity("flip", "T4", "T4_CLOTH", "Bridgewatch", 1234.0,
                0, 0, 0, 0, DateTimeOffset.UnixEpoch, 1);
            Assert.Equal("1,234", viewModel.ProfitDisplay(opportunity));

            // Invariant first: "1.234" is 1.234 (our own export's decimal), while a
            // grouped de-DE value like "1.234,5" falls through to the current culture.
            csvPath = WriteCsv([
                Header,
                $"g1,{Time(0)},Alice,s1,trade,T4_CLOTH,\"1\",\"1.234\",\"1.234,5\",grouped",
                $"g2,{Time(1)},Alice,s1,trade,T4_CLOTH,\"1\",\"1,5\",\"2,25\",comma decimal"
            ]);
            await using (var store = new JournalStore(":memory:"))
            {
                var service = new JournalService(store);
                var result = await service.ImportCsvResultAsync(csvPath);
                Assert.Equal(2, result.Imported);
                Assert.Equal(0, result.Skipped);
                var rows = await service.QueryAsync(new JournalFilter());
                var grouped = Assert.Single(rows, row => row.GroupId == "g1");
                Assert.Equal(1.234d, grouped.RealizedSilver);
                Assert.Equal(1234.5d, grouped.ProjectedSilver);
                var comma = Assert.Single(rows, row => row.GroupId == "g2");
                Assert.Equal(1.5d, comma.RealizedSilver);
                Assert.Equal(2.25d, comma.ProjectedSilver);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
            if (csvPath.Length > 0 && File.Exists(csvPath)) File.Delete(csvPath);
        }
    }

    // Finding 12: cancellation on the production batch path (null afterLeg selects
    // AddDetailedBatchAsync) aborts before any leg commits; the per-leg seam is separate.
    [Fact]
    public async Task AddBatchAsyncCancellationOnBatchPathCommitsNothing()
    {
        var entries = Enumerable.Range(0, 3).Select(index => new JournalEntryInput(
            "trade", new DateTimeOffset(2026, 12, 21, 12, index, 0, TimeSpan.Zero),
            "Alice", "s1", "T4_CLOTH", 1, 10 + index, 0, "note", $"g{index}")).ToArray();

        await using (var liveStore = new JournalStore(":memory:"))
        {
            var service = new JournalService(liveStore);
            using var live = new CancellationTokenSource();
            Assert.Equal(3, await service.AddBatchAsync(entries, null, live.Token));
            Assert.Equal(3, (await service.QueryAsync(new JournalFilter())).Count);
        }

        await using (var cancelledStore = new JournalStore(":memory:"))
        {
            var service = new JournalService(cancelledStore);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => service.AddBatchAsync(entries, null, cancelled.Token));
            Assert.Empty(await service.QueryAsync(new JournalFilter()));
        }
    }
}
