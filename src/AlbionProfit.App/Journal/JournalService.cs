using System.Globalization;
using System.Text;

using AlbionProfit.App.Common;

namespace AlbionProfit.App.Journal;

public sealed record JournalFilter(
    JournalPeriod Period = JournalPeriod.All,
    string? Key = null,
    string? Character = null,
    string? Session = null,
    string? Kind = null);

/// <summary>Application-facing journal: entries, filtered queries, KPIs and CSV round-trip.</summary>
public sealed class JournalService
{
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

    public async Task<IReadOnlyList<JournalDetail>> QueryAsync(
        JournalFilter filter, CancellationToken cancellationToken = default, int limit = 0)
    {
        int? year = null;
        int? month = null;
        var session = filter.Session;

        switch (filter.Period)
        {
            case JournalPeriod.Session:
                session = filter.Key ?? filter.Session;
                break;
            case JournalPeriod.Month:
                if (DateTimeOffset.TryParseExact((filter.Key ?? "") + "-01", "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var monthStart))
                {
                    year = monthStart.Year;
                    month = monthStart.Month;
                }
                else return []; // an invalid key must never degrade into "all entries"
                break;
            case JournalPeriod.Year:
                if (int.TryParse(filter.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedYear))
                    year = parsedYear;
                else return [];
                break;
        }

        return await _store.QueryDetailedAsync(filter.Character, session, year, month, filter.Kind,
            limit, cancellationToken).ConfigureAwait(false);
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
        var entries = await QueryAsync(filter, cancellationToken, limit: 0).ConfigureAwait(false);
        await using var writer = new StreamWriter(path, false, Encoding.UTF8);
        await writer.WriteLineAsync("group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes");
        foreach (var entry in entries)
        {
            await writer.WriteLineAsync(string.Join(",", new[]
            {
                CsvOut.Quote(entry.GroupId),
                entry.Timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                CsvOut.Quote(entry.CharacterId), CsvOut.Quote(entry.SessionId), CsvOut.Quote(entry.Kind), CsvOut.Quote(entry.ItemId),
                entry.Quantity.ToString("R", CultureInfo.InvariantCulture),
                entry.RealizedSilver.ToString("R", CultureInfo.InvariantCulture),
                entry.ProjectedSilver.ToString("R", CultureInfo.InvariantCulture),
                CsvOut.Quote(entry.Notes)
            }));
        }
        return entries.Count;
    }

    /// <summary>Rollback task from the most recent failed import, for shutdown to await.</summary>
    public Task? PendingRollback { get; private set; }

    public Task<int> ImportCsvAsync(string path, CancellationToken cancellationToken = default)
    {
        // Clear a previous import's rollback so shutdown never awaits a stale task.
        PendingRollback = null;
        return ImportCsvAsync(path, null, cancellationToken);
    }

    /// <summary>
    /// Imports the CSV; <paramref name="afterLeg"/> is an optional test seam invoked
    /// right after each committed leg so cancellation can be forced mid-group.
    /// </summary>
    internal async Task<int> ImportCsvAsync(string path, Action<string>? afterLeg,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path)) return 0;
        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        // Stage and validate the whole file in memory before writing anything. A bad
        // numeric value must never leave a partially imported journal behind.
        var rows = new List<(string Group, string Body, JournalEntryInput Entry)>();
        var allFields = ParseCsv(text);
        // A data row carries a parseable timestamp in field 1; a header does not.
        // Only drop the first row when it is a header, so a headerless file keeps
        // its first entry instead of silently losing it.
        var firstIsHeader = allFields.Count > 0
            && (allFields[0].Count < 2 || ParseTimestamp(allFields[0][1]) is null);
        foreach (var fields in firstIsHeader ? allFields.Skip(1) : allFields)
        {
            if (fields.Count < 10 || fields.All(field => field.Length == 0)) continue;
            var timestamp = ParseTimestamp(fields[1]);
            if (timestamp is null) continue;

            // Non-finite numbers (NaN, Infinity, 1e999, ...) and unparseable values
            // are error rows: skip them instead of storing NaN or a fabricated 0.
            var quantity = Parse(fields[6]);
            var realized = Parse(fields[7]);
            var projected = Parse(fields[8]);
            if (quantity is null || realized is null || projected is null) continue;

            // Only text columns were passed through CsvOut.Quote; numeric and timestamp
            // columns must keep their leading '-' or '+' verbatim. Extra unquoted
            // comma columns belong to the note, so rejoin fields 9.. before unescaping.
            var row = NormalizeRow(fields);
            var groupId = string.IsNullOrWhiteSpace(row[0])
                ? StableGroupId(row).ToString("N")
                : row[0].Trim();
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
        try
        {
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (bodiesPerGroup[row.Group] > 1 && !seenBodies.Add(row.Group + "\u001f" + row.Body)) continue;

                // Group existence is resolved once; an existing group is skipped as a unit.
                if (!checkedGroups.TryGetValue(row.Group, out var exists))
                {
                    exists = await _store.HasGroupAsync(row.Group, cancellationToken).ConfigureAwait(false);
                    checkedGroups[row.Group] = exists;
                }
                if (exists) continue;

                // Remember the group before writing its first leg: each leg commits its
                // own transaction, so cancellation must be able to undo a partial group.
                pendingGroups.Add(row.Group);
                await AddAsync(row.Entry, cancellationToken).ConfigureAwait(false);
                afterLeg?.Invoke(row.Group);
                imported++;
            }
            PendingRollback = null;
            return imported;
        }
        catch (Exception)
        {
            // HasGroupAsync skips a group as soon as any leg exists. Rolling every group
            // touched by this import back lets a retry start each one from scratch —
            // for cancellation and for any other failure while writing the file.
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

    /// <summary>Removes the single quote CsvOut adds in front of formula-like values.</summary>
    private static string UnescapeFormula(string value) =>
        AlbionProfit.App.Common.CsvOut.NeedsEscape(value) ? value[1..] : value;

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

    /// <summary>Parses a finite number, or null for a malformed/non-finite error row.</summary>
    private static double? Parse(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
        && double.IsFinite(result)
            ? result
            : null;

    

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

        if (current.Length > 0 || fields.Count > 0)
        {
            fields.Add(current.ToString());
            rows.Add(fields);
        }
        return rows;
    }
}
