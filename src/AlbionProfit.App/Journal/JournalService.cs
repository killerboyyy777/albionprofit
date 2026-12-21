using System.Globalization;
using System.Reflection;
using System.Text;

using AlbionProfit.App.Common;

namespace AlbionProfit.App.Journal;

public sealed record JournalFilter(
    JournalPeriod Period = JournalPeriod.All,
    string? Key = null,
    string? Character = null,
    string? Session = null,
    string? Kind = null);

/// <summary>Outcome of a CSV import: legs committed and data rows rejected as malformed.</summary>
public sealed record JournalImportResult(int Imported, int Skipped);

/// <summary>
/// A session carried by a full CSV export. Import recreates these rows so the journal
/// backfill can resolve a character for entries whose own character column was empty.
/// </summary>
public sealed record JournalSessionRecord(
    string Character, string Session, DateTimeOffset Started, DateTimeOffset? Closed);

/// <summary>Application-facing journal: entries, filtered queries, KPIs and CSV round-trip.</summary>
public sealed class JournalService
{
    private const string CurrentHeader =
        "group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes";
    // Appended after the entry rows by the full (backup) export. '#' cannot start a
    // data row, so import can switch modes without ever mistaking it for a header.
    private const string SessionSectionMarker =
        "#journal_sessions:character,session,started_utc,closed_utc";
    // ParseCsv splits the marker line on its commas, so the field that reaches import is
    // its first token. Compare against that exact token (after trim), never StartsWith:
    // a group id like "#journal_sessions:evil" must stay a data row, not switch modes.
    private static readonly string SessionSectionToken =
        SessionSectionMarker[..SessionSectionMarker.IndexOf(',')];
    // The store commits a whole AddDetailedBatchAsync (50 legs) in ONE transaction, so
    // the batch is the unit at which import checks cancellation and yields between
    // writes. The per-leg path exists only as a test seam for the cancellation tests.
    internal const int ImportBatchSize = 50;
    // Pre-e58971b exports. The first predates per-character entries; the second is
    // the final legacy shape, which already carried the character name.
    private const string LegacyHeader =
        "id,timestamp_utc,session,module,item,basis,quantity,revenue,cost,profit,note";
    private const string LegacyHeaderWithCharacter =
        "id,timestamp_utc,character,session,module,item,basis,quantity,revenue,cost,profit,note";

    private enum CsvLayout { Current, Legacy, LegacyWithCharacter }

    private readonly JournalStore _store;

    public JournalService(JournalStore store) =>
        _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<long> AddAsync(JournalEntryInput input, CancellationToken cancellationToken = default) =>
        _store.AddDetailedAsync(input, cancellationToken);

    /// <summary>Closes sessions a crash left open before the next startup session opens.</summary>
    public Task CloseStaleOpenSessionsAsync(string characterName, DateTimeOffset startedBeforeUtc,
        CancellationToken cancellationToken = default) =>
        _store.CloseStaleOpenSessionsAsync(characterName, startedBeforeUtc, cancellationToken);

    public Task<bool> UpdateAsync(long id, JournalEntryInput input, CancellationToken cancellationToken = default) =>
        _store.UpdateDetailedAsync(id, input, cancellationToken);

    public Task<int> DeleteAsync(string groupId, CancellationToken cancellationToken = default) =>
        _store.DeleteGroupAsync(groupId, cancellationToken);

    public Task StartSessionAsync(string characterName, string sessionId, DateTimeOffset startedUtc,
        CancellationToken cancellationToken = default) =>
        _store.StartSessionAsync(characterName, sessionId, startedUtc, cancellationToken);

    public Task CloseSessionAsync(string characterName, string sessionId, DateTimeOffset closedUtc,
        CancellationToken cancellationToken = default) =>
        _store.CloseSessionAsync(characterName, sessionId, closedUtc, cancellationToken);

    /// <summary>
    /// Translates a UI filter into the store's query parameters. Returns false for an
    /// invalid month/year key, which callers treat as "no rows" rather than "all rows".
    /// Shared by the grid query and CSV export so both apply identical rules.
    /// </summary>
    private static bool TryResolveQuery(JournalFilter filter,
        out string? character, out string? session, out int? year, out int? month, out string? kind)
    {
        character = filter.Character;
        kind = filter.Kind;
        year = null;
        month = null;
        session = filter.Session;
        switch (filter.Period)
        {
            case JournalPeriod.Session:
                session = filter.Key ?? filter.Session;
                return true;
            case JournalPeriod.Month:
                if (DateTimeOffset.TryParseExact((filter.Key ?? "") + "-01", "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var monthStart))
                {
                    year = monthStart.Year;
                    month = monthStart.Month;
                    return true;
                }
                return false;
            case JournalPeriod.Year:
                if (int.TryParse(filter.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedYear))
                {
                    year = parsedYear;
                    return true;
                }
                return false;
            default:
                return true;
        }
    }

    public async Task<IReadOnlyList<JournalDetail>> QueryAsync(
        JournalFilter filter, CancellationToken cancellationToken = default, int limit = 0)
    {
        if (!TryResolveQuery(filter, out var character, out var session,
                out var year, out var month, out var kind))
            return []; // an invalid key must never degrade into "all entries"

        return await _store.QueryDetailedAsync(character, session, year, month, kind,
            group: null, limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JournalSummary> SummaryAsync(
        JournalFilter filter, CancellationToken cancellationToken = default)
    {
        // One SQL aggregate; the paged grid never materializes the whole set here.
        if (filter.Period == JournalPeriod.Month
            && (filter.Key is null || !DateTimeOffset.TryParseExact(filter.Key + "-01", "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            return new JournalSummary(0, 0, 0, "", 0);
        if (filter.Period == JournalPeriod.Year
            && !int.TryParse(filter.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return new JournalSummary(0, 0, 0, "", 0);

        var session = filter.Period == JournalPeriod.Session ? filter.Key ?? filter.Session : filter.Session;
        var key = filter.Period == JournalPeriod.Session ? null : filter.Key;
        return await _store.GetFullSummaryAsync(filter.Period, key, filter.Character, filter.Kind,
            session, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> ExportCsvAsync(string path, JournalFilter filter, CancellationToken cancellationToken = default)
    {
        var valid = TryResolveQuery(filter, out var character, out var session,
            out var year, out var month, out var kind);

        // Before: QueryAsync buffered all 100k JournalDetail rows, and the synchronous
        // SQLite reader loop could run on the UI thread — 2.1 s export, 1.07–1.18 s of
        // it blocking. After: the whole export runs on a worker and rows are streamed
        // straight from the reader to the writer; header, escaping and count are
        // byte-for-byte unchanged.
        return await Task.Run(async () =>
        {
            await using var writer = new StreamWriter(path, false, Encoding.UTF8);
            await writer.WriteLineAsync(CurrentHeader);
            if (!valid) return 0; // same header-only file as the old QueryAsync([]) path
            var count = 0;
            await foreach (var entry in _store.StreamDetailedAsync(character, session, year, month, kind,
                               cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                await writer.WriteLineAsync(FormatEntryRow(entry));
                count++;
            }
            return count;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    // JournalStore has no session-row read API (only a per-character open-session lookup
    // and session ids derived from entries). The full backup reaches the store's composed
    // SqliteDatabase through this single private-field seam so the real journal_sessions
    // rows - not ones synthesized from entries - can be exported verbatim. If the store
    // gains a public session enumerator, swap this seam for that call.
    private static readonly FieldInfo StoreDatabaseField =
        typeof(JournalStore).GetField("_db", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException(
            "JournalStore no longer exposes its database; the full backup needs a session read API.");

    /// <summary>
    /// Reads the actual journal_sessions rows as their stored timestamp strings, so
    /// sub-millisecond precision, zero-entry sessions, open sessions and a session's own
    /// character survive the backup. Uses the store's connection and gate rather than a
    /// second connection, so the read never races a session write.
    /// </summary>
    private async Task<List<(string Character, string Session, string Started, string? Closed)>>
        ReadSessionRowsAsync(CancellationToken cancellationToken)
    {
        var db = (SqliteDatabase)StoreDatabaseField.GetValue(_store)!;
        await db.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = db.CreateCommand();
            command.CommandText =
                "SELECT character_name, session_id, started_utc, closed_utc FROM journal_sessions " +
                "ORDER BY character_name, session_id";
            var sessions = new List<(string, string, string, string?)>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                sessions.Add((
                    reader.IsDBNull(0) ? "" : reader.GetString(0),
                    reader.IsDBNull(1) ? "" : reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
            return sessions;
        }
        finally
        {
            db.Gate.Release();
        }
    }

    /// <summary>
    /// Full backup export: every journal row regardless of the UI filter, followed by a
    /// session section holding the REAL journal_sessions rows (character/session/started/
    /// closed) with their stored timestamp precision. The ordinary <see cref="ExportCsvAsync"/>
    /// is unchanged for the current UI button. There is no UI or backup caller yet; the
    /// owner wiring backup/restore should call this method. On import these rows recreate
    /// <c>journal_sessions</c> exactly - including zero-entry and still-open sessions - so
    /// a fresh database's backfill can resolve a character for legacy entries that carried
    /// no character column.
    /// </summary>
    public async Task<int> ExportFullCsvAsync(string path, CancellationToken cancellationToken = default)
    {
        // Same off-dispatcher streaming path as the filtered export.
        return await Task.Run(async () =>
        {
            var sessions = await ReadSessionRowsAsync(cancellationToken).ConfigureAwait(false);
            await using var writer = new StreamWriter(path, false, Encoding.UTF8);
            await writer.WriteLineAsync(CurrentHeader);
            var count = 0;
            await foreach (var entry in _store.StreamDetailedAsync(cancellationToken: cancellationToken)
                               .ConfigureAwait(false))
            {
                await writer.WriteLineAsync(FormatEntryRow(entry));
                count++;
            }
            await writer.WriteLineAsync(SessionSectionMarker);
            foreach (var (character, session, started, closed) in sessions)
                await writer.WriteLineAsync(string.Join(",",
                    CsvOut.Quote(character), CsvOut.Quote(session),
                    CsvOut.Quote(started), CsvOut.Quote(closed)));
            return count;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private static string FormatEntryRow(JournalDetail entry) => string.Join(",", new[]
    {
        CsvOut.Quote(entry.GroupId),
        FormatTimestamp(entry.Timestamp),
        CsvOut.Quote(entry.CharacterId), CsvOut.Quote(entry.SessionId), CsvOut.Quote(entry.Kind), CsvOut.Quote(entry.ItemId),
        entry.Quantity.ToString("R", CultureInfo.InvariantCulture),
        entry.RealizedSilver.ToString("R", CultureInfo.InvariantCulture),
        entry.ProjectedSilver.ToString("R", CultureInfo.InvariantCulture),
        CsvOut.Quote(entry.Notes)
    });

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>Rollback task from the most recent failed import, for shutdown to await.</summary>
    public Task? PendingRollback { get; private set; }

    /// <summary>Imports the CSV and returns the number of committed legs (existing callers).</summary>
    public async Task<int> ImportCsvAsync(string path, CancellationToken cancellationToken = default) =>
        (await ImportCsvResultAsync(path, cancellationToken).ConfigureAwait(false)).Imported;

    /// <summary>
    /// Imports the CSV and reports both committed legs and data rows skipped as malformed.
    /// Use this when the caller needs to tell the user that rows were dropped.
    /// </summary>
    public Task<JournalImportResult> ImportCsvResultAsync(
        string path, CancellationToken cancellationToken = default) =>
        ImportCsvResultAsync(path, null, cancellationToken);

    /// <summary>
    /// Imports the CSV; <paramref name="afterLeg"/> is an optional test seam invoked
    /// right after each committed leg so cancellation can be forced mid-group. Kept for
    /// the cancellation/rollback tests and shares the worker core with the public API.
    /// </summary>
    internal async Task<int> ImportCsvAsync(string path, Action<string>? afterLeg,
        CancellationToken cancellationToken = default) =>
        (await ImportCsvResultAsync(path, afterLeg, cancellationToken).ConfigureAwait(false)).Imported;

    /// <summary>
    /// Single off-load entry point. Microsoft.Data.Sqlite's "async" calls complete
    /// synchronously, so without Task.Run a large import pins the dispatcher and the
    /// Cancel button cannot even be clicked. Export already works this way.
    /// </summary>
    internal Task<JournalImportResult> ImportCsvResultAsync(
        string path, Action<string>? afterLeg, CancellationToken cancellationToken = default)
    {
        // Clear a previous import's rollback so shutdown never awaits a stale task.
        PendingRollback = null;
        // None here on purpose: the core still sees the caller's token and must be
        // allowed to run its rollback before rethrowing OperationCanceledException.
        return Task.Run(() => RunImportAsync(path, afterLeg, cancellationToken), CancellationToken.None);
    }

    /// <summary>
    /// Writes one batch of legs through the store's batch API, which commits all 50 legs
    /// in a single transaction. The batch is the checkpoint at which import checks
    /// cancellation and reports progress; passing <paramref name="afterLeg"/> selects the
    /// per-leg path so a test can force cancellation after a specific leg.
    /// </summary>
    internal async Task<int> AddBatchAsync(
        IReadOnlyList<JournalEntryInput> entries, Action<string>? afterLeg, CancellationToken cancellationToken)
    {
        // Production writes the whole batch as one transaction. The test seam keeps the
        // per-leg path so cancellation can still be forced after a specific leg.
        if (afterLeg is null)
            return await _store.AddDetailedBatchAsync(entries, cancellationToken).ConfigureAwait(false);

        var added = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await AddAsync(entry, cancellationToken).ConfigureAwait(false);
            afterLeg?.Invoke(entry.GroupId ?? "");
            added++;
        }
        return added;
    }

    private async Task<JournalImportResult> RunImportAsync(
        string path, Action<string>? afterLeg, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return new JournalImportResult(0, 0);
        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        // Stage and validate the whole file in memory before writing anything. A bad
        // numeric value must never leave a partially imported journal behind.
        var rows = new List<(string Group, string Body, JournalEntryInput Entry)>();
        var sessions = new List<JournalSessionRecord>();
        var skipped = 0;
        var inSessionSection = false;
        var allFields = ParseCsv(text);
        // A data row carries a parseable timestamp in field 1; a header does not.
        // Only drop the first row when it is a header, so a headerless file keeps
        // its first entry instead of silently losing it.
        var firstIsHeader = allFields.Count > 0
            && (allFields[0].Count < 2 || ParseTimestamp(allFields[0][1]) is null);
        // Recognize the header before touching a single row: an unrecognized shape
        // must never be read positionally, which would silently shift every field.
        var layout = firstIsHeader ? ResolveLayout(allFields[0], nameof(path)) : CsvLayout.Current;
        var minimumFields = layout switch
        {
            CsvLayout.Legacy => 11,
            CsvLayout.LegacyWithCharacter => 12,
            _ => 10
        };
        foreach (var fields in firstIsHeader ? allFields.Skip(1) : allFields)
        {
            // A full backup export appends the session section after the entry rows.
            if (fields.Count > 0
                && string.Equals(fields[0].Trim(), SessionSectionToken, StringComparison.Ordinal))
            {
                inSessionSection = true;
                continue; // the marker is not a data row and is not "skipped"
            }
            if (inSessionSection)
            {
                if (fields.Count < 4 || fields.All(field => field.Length == 0)) { skipped++; continue; }
                var character = UnescapeFormula(fields[0]);
                var session = UnescapeFormula(fields[1]);
                var startedText = UnescapeFormula(fields[2]);
                var closedText = UnescapeFormula(fields[3]);
                var started = ParseTimestamp(startedText);
                // An empty closed column means the session is still open; never invent a
                // close time (an invented close makes an open session retention-prunable).
                var closed = string.IsNullOrEmpty(closedText) ? null : ParseTimestamp(closedText);
                if (string.IsNullOrWhiteSpace(session) || started is null
                    || (!string.IsNullOrEmpty(closedText) && closed is null)) { skipped++; continue; }
                sessions.Add(new JournalSessionRecord(character, session, started.Value, closed));
                continue;
            }
            if (fields.Count < minimumFields || fields.All(field => field.Length == 0)) { skipped++; continue; }
            var timestamp = ParseTimestamp(fields[1]);
            if (timestamp is null) { skipped++; continue; }

            // Only text columns were passed through CsvOut.Quote; numeric and timestamp
            // columns must keep their leading '-' or '+' verbatim. Extra unquoted
            // comma columns belong to the note, so rejoin fields 9.. before unescaping.
            // Legacy rows are first reordered onto this layout, so parsing the numbers
            // from the normalized row keeps them aligned with their header names.
            var row = layout == CsvLayout.Current
                ? NormalizeRow(fields)
                : NormalizeLegacyRow(fields, layout);

            // Non-finite numbers (NaN, Infinity, 1e999, ...) and unparseable values
            // are error rows: skip them instead of storing NaN or a fabricated 0.
            var quantity = Parse(row[6]);
            var realized = Parse(row[7]);
            var projected = Parse(row[8]);
            if (quantity is null || realized is null || projected is null) { skipped++; continue; }

            // Whitespace only decides emptiness; the group id itself is kept verbatim so
            // import does not silently rewrite "g-trim " into a different group.
            var groupId = string.IsNullOrWhiteSpace(row[0])
                ? StableGroupId(row).ToString("N")
                : row[0];
            rows.Add((groupId, string.Join("\u001f", row), new JournalEntryInput(
                row[4], timestamp.Value, row[2], row[3], row[5],
                quantity.Value, realized.Value, projected.Value, row[9], groupId)));
        }

        // Groups whose legs are all identical keep every row (they are distinct legs).
        // For a group with mixed bodies, a repeated body is an accidental duplicate
        // (e.g. two exports concatenated) and is kept only once.
        var bodiesPerGroup = rows.GroupBy(row => row.Group, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.Select(row => row.Body).Distinct(StringComparer.Ordinal).Count(),
                StringComparer.Ordinal);
        // The exact set of legs each group will write after the intra-file dedup below.
        // Completeness means every planned leg is already stored, not merely that the
        // row count matches: a reused group id with different or duplicate bodies must
        // be repaired rather than skipped.
        // Multiset counts, not a set: two identical planned legs must require two stored
        // legs, and three stored duplicates must not satisfy a two-leg plan.
        var plannedByGroup = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var plannedBodies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (bodiesPerGroup[row.Group] > 1 && !plannedBodies.Add(row.Group + "\u001f" + row.Body)) continue;
            if (!plannedByGroup.TryGetValue(row.Group, out var signatures))
                plannedByGroup[row.Group] = signatures = new Dictionary<string, int>(StringComparer.Ordinal);
            var signature = LegSignature(row.Entry);
            signatures[signature] = signatures.GetValueOrDefault(signature) + 1;
        }
        var seenBodies = new HashSet<string>(StringComparer.Ordinal);
        var checkedGroups = new Dictionary<string, bool>(StringComparer.Ordinal);
        var pendingGroups = new HashSet<string>(StringComparer.Ordinal);
        // A session-less row is rejected by AddDetailedAsync only after it has opened
        // its own transaction. Validate the whole staged file before writing anything
        // so such a row cannot leave earlier committed legs of a group behind.
        foreach (var row in rows)
            if (string.IsNullOrWhiteSpace(row.Entry.SessionId))
                throw new ArgumentException("Every journal import row requires a session id.", nameof(path));

        var imported = 0;
        var batch = new List<JournalEntryInput>(ImportBatchSize);
        try
        {
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (bodiesPerGroup[row.Group] > 1 && !seenBodies.Add(row.Group + "\u001f" + row.Body)) continue;

                // Group completeness is resolved once. A group is skipped only when every
                // leg the CSV plans for it is already stored. A boolean "any leg exists"
                // check used to skip a group left half-written by a hard kill (no rollback),
                // so its missing legs were never imported. An incomplete group is removed
                // first so the retry writes exactly the planned legs, without duplicates.
                if (!checkedGroups.TryGetValue(row.Group, out var complete))
                {
                    var stored = await _store.QueryDetailedAsync(group: row.Group,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    var storedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var signature in stored.Select(LegSignature))
                        storedCounts[signature] = storedCounts.GetValueOrDefault(signature) + 1;
                    var plannedCounts = plannedByGroup[row.Group];
                    complete = plannedCounts.Count == storedCounts.Count
                               && plannedCounts.All(pair =>
                                   storedCounts.TryGetValue(pair.Key, out var count) && count == pair.Value);
                    checkedGroups[row.Group] = complete;
                    if (!complete && stored.Count > 0)
                        await DeleteAsync(row.Group, cancellationToken).ConfigureAwait(false);
                }
                if (complete) continue;

                // Remember the group before queuing its first leg: each leg commits its
                // own transaction, so cancellation must be able to undo a partial group.
                pendingGroups.Add(row.Group);
                batch.Add(row.Entry);
                if (batch.Count >= ImportBatchSize)
                {
                    imported += await AddBatchAsync(batch, afterLeg, cancellationToken).ConfigureAwait(false);
                    batch.Clear();
                    cancellationToken.ThrowIfCancellationRequested(); // checkpoint between batches
                }
            }
            if (batch.Count > 0)
                imported += await AddBatchAsync(batch, afterLeg, cancellationToken).ConfigureAwait(false);

            // Restore the full export's sessions only after every entry committed, so a
            // cancelled or failed import leaves neither partial groups nor session rows.
            foreach (var session in sessions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _store.StartSessionAsync(session.Character, session.Session, session.Started,
                    cancellationToken).ConfigureAwait(false);
                if (session.Closed is { } closed)
                    await _store.CloseSessionAsync(session.Character, session.Session, closed,
                        cancellationToken).ConfigureAwait(false);
            }
            PendingRollback = null;
            return new JournalImportResult(imported, skipped);
        }
        catch (Exception)
        {
            // Rolling every group touched by this import back lets a retry start each one
            // from scratch — for cancellation and for any other failure while writing the file.
            // Publish the task so a shutdown that stops waiting can still await it.
            var rollback = Task.Run(async () =>
            {
                foreach (var group in pendingGroups)
                    await DeleteAsync(group, CancellationToken.None).ConfigureAwait(false);
            });
            PendingRollback = rollback;
            await rollback.ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Collapses a CSV row to its ten logical columns. Extra unquoted comma columns
    /// are rejoined into the note (field 9), then text columns lose the formula prefix.
    /// </summary>
    private static string[] NormalizeRow(IReadOnlyList<string> fields)
    {
        var row = new string[10];
        for (var index = 0; index < 9; index++) row[index] = fields[index];
        row[9] = string.Join(",", fields.Skip(9));
        foreach (var index in new[] { 0, 2, 3, 4, 5, 9 }) row[index] = UnescapeFormula(row[index]);
        return row;
    }

    /// <summary>
    /// Reorders a pre-e58971b row onto today's ten logical columns by header name,
    /// never by position. Legacy basis and profit have no current equivalent;
    /// revenue/cost are the realized/projected silver pair. An export without a
    /// character column keeps the empty character the store uses for those rows.
    /// </summary>
    private static string[] NormalizeLegacyRow(IReadOnlyList<string> fields, CsvLayout layout)
    {
        var withCharacter = layout == CsvLayout.LegacyWithCharacter;
        var offset = withCharacter ? 1 : 0;
        var reordered = new List<string>
        {
            fields[0], fields[1],
            withCharacter ? fields[2] : "",
            fields[2 + offset], fields[3 + offset], fields[4 + offset],
            fields[6 + offset], fields[7 + offset], fields[8 + offset]
        };
        // Everything after profit is the note; extra comma columns rejoin into it
        // through the same path the current layout uses.
        reordered.AddRange(fields.Skip(10 + offset));
        return NormalizeRow(reordered);
    }

    private static CsvLayout ResolveLayout(IReadOnlyList<string> fields, string paramName)
    {
        var header = string.Join(",", fields.Select(field => field.Trim()));
        if (string.Equals(header, CurrentHeader, StringComparison.OrdinalIgnoreCase))
            return CsvLayout.Current;
        if (string.Equals(header, LegacyHeader, StringComparison.OrdinalIgnoreCase))
            return CsvLayout.Legacy;
        if (string.Equals(header, LegacyHeaderWithCharacter, StringComparison.OrdinalIgnoreCase))
            return CsvLayout.LegacyWithCharacter;
        throw new ArgumentException(
            $"Unrecognized journal CSV header. Expected '{CurrentHeader}' (current), " +
            $"'{LegacyHeader}' or '{LegacyHeaderWithCharacter}' (legacy); received '{header}'.",
            paramName);
    }

    /// <summary>Canonical leg identity used to compare stored rows with planned CSV legs.</summary>
    private static string LegSignature(JournalEntryInput entry) => string.Join("\u001f",
        entry.Timestamp.ToUniversalTime().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        entry.CharacterId, entry.SessionId, entry.Kind, entry.ItemId,
        entry.Quantity.ToString("R", CultureInfo.InvariantCulture),
        entry.RealizedSilver.ToString("R", CultureInfo.InvariantCulture),
        entry.ProjectedSilver.ToString("R", CultureInfo.InvariantCulture), entry.Notes);

    private static string LegSignature(JournalDetail detail) => string.Join("\u001f",
        detail.Timestamp.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        detail.CharacterId, detail.SessionId, detail.Kind, detail.ItemId,
        detail.Quantity.ToString("R", CultureInfo.InvariantCulture),
        detail.RealizedSilver.ToString("R", CultureInfo.InvariantCulture),
        detail.ProjectedSilver.ToString("R", CultureInfo.InvariantCulture), detail.Notes);

    /// <summary>
    /// Removes only the single quote CsvOut adds in front of a formula-like value. A
    /// hand-authored value that merely starts with a formula character (=, -, +, @,
    /// tab, CR) carries no exported prefix, so its first character must survive import.
    /// </summary>
    private static string UnescapeFormula(string value) =>
        value.Length > 0 && value[0] == '\'' && CsvOut.NeedsEscape(value[1..])
            ? value[1..]
            : value;

    private static DateTimeOffset? ParseTimestamp(string value)
    {
        if (DateTimeOffset.TryParseExact(value, "yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var exact))
            return exact;
        if (DateTimeOffset.TryParseExact(value, "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out exact))
            return exact;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return parsed;
        return null;
    }

    private static Guid StableGroupId(IReadOnlyList<string> fields)
    {
        var payload = string.Join("\u001f", fields.Skip(1));
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return new Guid(hash.AsSpan(0, 16).ToArray());
    }

    /// <summary>
    /// Parses a finite number, or null for a malformed/non-finite error row. Our own CSV
    /// export writes every number with "R"/InvariantCulture, so invariant is tried FIRST:
    /// under a comma-decimal culture (de-DE) a CurrentCulture-first parse would read the
    /// exported "1.5"/"1234.5"/"-0.25" as 15/12345/-25 by treating '.' as a group
    /// separator. Fields invariant rejects go to the earlier comma-decimal-without-dot
    /// fix, then to CurrentCulture for hand-authored files (de-DE "1.234" grouping,
    /// "1.234,5" decimal, "1,5" comma decimal).
    /// </summary>
    private static double? Parse(string value)
    {
        var text = value.Trim();
        double result;
        // App export round-trip: "R" is invariant and never uses a comma separator.
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out result)
            && double.IsFinite(result))
            return result;
        // A comma is an unambiguous decimal separator when the field has no '.' (de-DE
        // Excel rewrites 1.5 as 1,5, which invariant Float above rejects), so keep
        // resolving that shape before the group-separator-aware culture parse.
        if (text.Contains(',') && !text.Contains('.'))
        {
            var normalized = text.Replace(',', '.');
            if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out result)
                && double.IsFinite(result))
                return result;
        }
        // Hand-authored files in the ambient culture: Number (not Float) admits the
        // group separators a spreadsheet writes, so de-DE "1.234,5" reads as 1234.5.
        if (double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out result)
            && double.IsFinite(result))
            return result;
        return null;
    }

    

    /// <summary>RFC 4180 reader: commas, doubled quotes and newlines inside quoted fields.</summary>
    private static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var fields = new List<string>();
        var current = new StringBuilder();
        var quoted = false;

        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quoted)
            {
                if (character == '"')
                {
                    if (index + 1 < text.Length && text[index + 1] == '"')
                    {
                        current.Append('"');
                        index++;
                    }
                    else quoted = false;
                }
                else current.Append(character); // embedded newline is part of the field
                continue;
            }

            if (character == '"' && current.Length == 0) quoted = true;
            else if (character == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else if (character is '\r' or '\n')
            {
                if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
                fields.Add(current.ToString());
                current.Clear();
                rows.Add(fields);
                fields = [];
            }
            else current.Append(character);
        }

        // EOF inside a quoted field is malformed: the open quote swallowed every
        // following row into this one note. Discard it instead of importing a row
        // whose fields no longer line up with their header names.
        if (quoted) return rows;
        if (current.Length > 0 || fields.Count > 0)
        {
            fields.Add(current.ToString());
            rows.Add(fields);
        }
        return rows;
    }
}
