using AlbionProfit.App;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Journal;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlbionProfit.Tests;

/// <summary>
/// Startup-sweep findings 1-3: CSV formula unescaping, sanitized capture errors and
/// disposing a connection whose WAL pragma fails. The class swaps the process-wide
/// CaptureLog sink, so it belongs to the opt-out collection that serializes with the
/// other static-state swappers.
/// </summary>
[Collection("StaticAppServices")]
public sealed class SweepStartupCsvTests
{
    private const string Header =
        "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";

    private static string QuotedField(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static string Row(string group, string when, string quotedNoteField) =>
        $"{group},{when},Alice,s1,trade,T4_CLOTH,1,100,0,{quotedNoteField}";

    private static string WriteCsv(IEnumerable<string> lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-sweep-startup-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static SqliteConnection Raw(string path) => new(
        new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());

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

    /// <summary>
    /// Finding 1: UnescapeFormula used to strip value[0] whenever CsvOut.NeedsEscape
    /// flagged the value. A hand-authored value starting with any formula character
    /// therefore lost that character. Only the single apostrophe the exporter adds
    /// may be stripped.
    /// </summary>
    [Fact]
    public async Task ImportKeepsHandAuthoredFormulaPrefixAndOnlyUnescapesTheExporterQuote()
    {
        // '=' '+' '-' '@' tab and CR are exactly CsvOut.IsFormulaStart's characters.
        var leading = new[] { '=', '-', '+', '@', '\t', '\r' };
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = new List<string> { Header };
        for (var index = 0; index < leading.Length; index++)
        {
            var note = $"{leading[index]}1+1, with comma {index}";
            var group = $"lead{index}";
            expected[group] = note;
            lines.Add(Row(group, $"2026-12-20T12:{index + 10:00}:00.000Z", QuotedField(note)));
        }

        // A genuine export of a formula value carries one extra apostrophe; import
        // must still reverse exactly that prefix.
        const string exportedValue = "=SUM(A1),keep";
        expected["exported"] = exportedValue;
        lines.Add(Row("exported", "2026-12-20T12:30:00.000Z", CsvOut.Quote(exportedValue))); // already csv-quoted

        var path = WriteCsv(lines);
        try
        {
            await using var store = new JournalStore(":memory:");
            var service = new JournalService(store);

            Assert.Equal(expected.Count, await service.ImportCsvAsync(path));
            var rows = await service.QueryAsync(new JournalFilter());
            Assert.Equal(expected.Count, rows.Count);
            foreach (var row in rows)
                Assert.Equal(expected[row.GroupId], row.Notes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Finding 2: WriteError used to log exception.ToString(), writing absolute user
    /// paths into app.log and LastError. The in-app sink must now carry only the
    /// exception type plus a message with absolute paths reduced to a file name.
    /// </summary>
    [Fact]
    public void WriteErrorSanitizesWindowsPathsButStillNamesTheExceptionType()
    {
        const string path = @"C:\Users\Jona\AppData\Local\Packages\AlbionProfit\cache\market.db";
        var exception = new IOException($"Access to the path '{path}' is denied.");
        var sink = new RecordingSink();
        var previous = CaptureLog.ErrorSink;
        try
        {
            CaptureLog.ErrorSink = sink;

            CaptureLog.WriteError(typeof(SweepStartupCsvTests), exception);

            var logged = sink.LastError ?? "";
            Assert.Contains(nameof(IOException), logged, StringComparison.Ordinal);
            Assert.Contains("market.db", logged, StringComparison.Ordinal);
            Assert.Contains("Access to the path", logged, StringComparison.Ordinal);
            Assert.False(logged.Contains("C:\\", StringComparison.OrdinalIgnoreCase), logged);
            Assert.False(logged.Contains("Users", StringComparison.OrdinalIgnoreCase), logged);
            Assert.False(logged.Contains("Jona", StringComparison.OrdinalIgnoreCase), logged);
            Assert.False(logged.Contains("Packages", StringComparison.OrdinalIgnoreCase), logged);
        }
        finally
        {
            CaptureLog.ErrorSink = previous;
        }
    }

    /// <summary>
    /// Finding 3: a failed WAL pragma used to leave the freshly opened connection
    /// undisposed, keeping a read-only database file locked until GC. The constructor
    /// must throw and the file must be deletable immediately afterwards.
    /// </summary>
    [Fact]
    public void FailedWalPragmaOnReadOnlyFileThrowsAndLeavesTheFileDeletable()
    {
        var path = Path.Combine(Path.GetTempPath(), $"albionprofit-wal-pragma-{Guid.NewGuid():N}.db");
        var wal = path + "-wal";
        var shm = path + "-shm";
        try
        {
            // Stamp the current schema version so the earlier downgrade guard passes
            // and the failure comes from PRAGMA journal_mode=WAL itself.
            using (var raw = Raw(path))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText =
                    "PRAGMA journal_mode=DELETE; CREATE TABLE probe(x INTEGER); " +
                    $"PRAGMA user_version = {SqliteDatabase.CurrentSchemaVersion};";
                command.ExecuteNonQuery();
            }
            File.SetAttributes(path, FileAttributes.ReadOnly);

            var exception = Assert.ThrowsAny<SqliteException>(() => new SqliteDatabase(path));
            Assert.Contains("readonly", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("schema version", exception.Message);

            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path); // throws IOException if the failed constructor leaked its handle
            Assert.False(File.Exists(path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(wal);
            TryDelete(shm);
            TryDelete(path);
        }
    }

    private sealed class RecordingSink : ICaptureErrorSink
    {
        public string? LastError { get; private set; }

        public void SetLastError(string? message) => LastError = message;
    }
}
