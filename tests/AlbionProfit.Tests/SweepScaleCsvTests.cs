using System.Globalization;

using AlbionProfit.App.Journal;

using Microsoft.Data.Sqlite;

using Xunit;

namespace AlbionProfit.Tests;

/// <summary>Regression coverage for the large-journal CSV sweep: dispatcher off-load,
/// comma-decimal rows with a skipped count, and full backup export/import of sessions.</summary>
public sealed class SweepScaleCsvTests
{
    private const string Header =
        "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";

    private static string Time(int minute) =>
        new DateTimeOffset(2026, 12, 21, 12, minute, 0, TimeSpan.Zero)
            .UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string Row(string group, int minute, string qty, string realized, string projected, string note) =>
        $"{group},{Time(minute)},Alice,s1,trade,T4_CLOTH,{qty},{realized},{projected},{note}";

    private static string WriteCsv(IEnumerable<string> lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-sweep-scale-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch (IOException) { /* best-effort cleanup */ }
        catch (UnauthorizedAccessException) { /* best-effort cleanup */ }
    }

    // ---- Finding 2: the import write loop runs off the calling (UI) thread ----

    [Fact]
    public async Task ImportRunsOnAWorkerSoTheCallerThreadStaysFreeWhileWriting()
    {
        var path = WriteCsv([
            Header,
            Row("g1", 0, "1", "10", "0", "first"),
            Row("g1", 1, "1", "20", "0", "second")
        ]);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            var callerThread = Environment.CurrentManagedThreadId;
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workerThread = 0;
            Task<JournalImportResult>? import = null;
            try
            {
                import = service.ImportCsvResultAsync(path, leg =>
                {
                    workerThread = Environment.CurrentManagedThreadId;
                    reached.TrySetResult();
                    // Block the write until the caller proves it is free to do other work.
                    release.Task.GetAwaiter().GetResult();
                }, CancellationToken.None);

                // If the loop ran on this thread, the call above would never have returned.
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(import.IsCompleted);
                Assert.NotEqual(callerThread, workerThread);
            }
            finally
            {
                release.TrySetResult(); // never leave a thread blocked on a failed assertion
            }

            var result = await import!;
            Assert.Equal(2, result.Imported);
            Assert.Equal(2, (await service.QueryAsync(new JournalFilter())).Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CancellingAfterABatchBoundaryRollsBackTheWholeGroupAndRetryCompletesIt()
    {
        var lines = new List<string> { Header };
        for (var minute = 0; minute < 60; minute++)
            lines.Add(Row("big", minute, "1", "1", "0", $"leg-{minute}"));
        var path = WriteCsv(lines);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);
            using var cts = new CancellationTokenSource();
            var legsSeen = 0;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.ImportCsvAsync(path, _ =>
                {
                    if (++legsSeen > JournalService.ImportBatchSize) cts.Cancel();
                }, cts.Token));

            Assert.False(await store.HasGroupAsync("big"));
            Assert.Equal(0, (await service.SummaryAsync(new JournalFilter())).Count);

            // The retry starts from a clean group and writes every leg, including
            // those beyond the first batch.
            Assert.Equal(60, await service.ImportCsvAsync(path));
            Assert.Equal(60, (await service.SummaryAsync(new JournalFilter())).Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- Finding 6: comma decimals import, malformed rows are reported as skipped ----

    [Fact]
    public async Task CommaDecimalsImportAndSkippedRowsAreReported()
    {
        var path = WriteCsv([
            Header,
            $"g1,{Time(0)},Alice,s1,trade,T4_CLOTH,1,\"1,5\",\"2,25\",comma decimals",
            Row("g2", 1, "1", "100", "0", "good"),
            Row("g3", 2, "1", "NaN", "0", "bad number"),
            $"g4,not-a-date,Alice,s1,trade,T4_CLOTH,1,10,0,bad date"
        ]);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);

            var result = await service.ImportCsvResultAsync(path);

            Assert.Equal(2, result.Imported);
            Assert.Equal(2, result.Skipped);
            var rows = await service.QueryAsync(new JournalFilter());
            Assert.Equal(2, rows.Count);
            var comma = Assert.Single(rows, row => row.GroupId == "g1");
            Assert.Equal(1.5d, comma.RealizedSilver);
            Assert.Equal(2.25d, comma.ProjectedSilver);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- Finding 8: full export ignores the filter, carries sessions, and import restores them ----

    [Fact]
    public async Task FullExportIncludesSessionsAndImportRestoresThemIntoAFreshDatabase()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"albionprofit-sweep-scale-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var sourcePath = Path.Combine(directory, "source.db");
        var destinationPath = Path.Combine(directory, "destination.db");
        var csvPath = Path.Combine(directory, "backup.csv");
        try
        {
            await using (var sourceStore = new JournalStore(sourcePath))
            {
                await sourceStore.StartBucketRebuildAsync();
                // Real session rows are durable state; the full export no longer synthesizes
                // them from entries, so create them explicitly like the app does.
                await sourceStore.StartSessionAsync("Alice", "sess-A",
                    new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero));
                await sourceStore.CloseSessionAsync("Alice", "sess-A",
                    new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
                await sourceStore.StartSessionAsync("Bob", "sess-B",
                    new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
                var source = new JournalService(sourceStore);
                await source.AddAsync(new JournalEntryInput("trade",
                    new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero),
                    "Alice", "sess-A", "T4_CLOTH", 1, 100, 0, "alice", "gA"));
                await source.AddAsync(new JournalEntryInput("trade",
                    new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero),
                    "Bob", "sess-B", "T5_BOW", 1, 200, 0, "bob", "gB"));

                Assert.Equal(2, await source.ExportFullCsvAsync(csvPath));
            }

            var csv = File.ReadAllText(csvPath);
            Assert.Contains("#journal_sessions:", csv, StringComparison.Ordinal);
            Assert.Contains("\"sess-A\"", csv, StringComparison.Ordinal);
            Assert.Contains("\"sess-B\"", csv, StringComparison.Ordinal);

            await using (var destinationStore = new JournalStore(destinationPath))
            {
                await destinationStore.StartBucketRebuildAsync();
                var destination = new JournalService(destinationStore);

                var result = await destination.ImportCsvResultAsync(csvPath);

                Assert.Equal(2, result.Imported);
                Assert.Equal(0, result.Skipped);
                Assert.Equal(2, (await destination.SummaryAsync(new JournalFilter())).Count);
            }

            // journal_sessions is durable state with no read API on the store; query it directly.
            using var raw = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = destinationPath, Pooling = false }.ToString());
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText =
                "SELECT character_name || ':' || session_id FROM journal_sessions ORDER BY character_name";
            var pairs = new List<string>();
            using var reader = command.ExecuteReader();
            while (reader.Read()) pairs.Add(reader.GetString(0));
            Assert.Equal(new[] { "Alice:sess-A", "Bob:sess-B" }, pairs);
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
                TryDelete(path);
            Directory.Delete(directory, true);
        }
    }
}
