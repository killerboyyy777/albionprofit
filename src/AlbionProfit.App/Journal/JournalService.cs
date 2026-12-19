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

    public Task<bool> UpdateAsync(long id, JournalEntryInput input, CancellationToken cancellationToken = default) =>
        _store.UpdateDetailedAsync(id, input, cancellationToken);

    public Task<int> DeleteAsync(string groupId, CancellationToken cancellationToken = default) =>
        _store.DeleteGroupAsync(groupId, cancellationToken);

    public async Task<IReadOnlyList<JournalDetail>> QueryAsync(
        JournalFilter filter, CancellationToken cancellationToken = default)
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
                if (int.TryParse(filter.Key, out var parsedYear)) year = parsedYear;
                else return [];
                break;
        }

        return await _store.QueryDetailedAsync(filter.Character, session, year, month, filter.Kind, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<JournalSummary> SummaryAsync(
        JournalFilter filter, CancellationToken cancellationToken = default)
    {
        var entries = await QueryAsync(filter, cancellationToken).ConfigureAwait(false);
        var best = entries.OrderByDescending(entry => entry.RealizedSilver + entry.ProjectedSilver).FirstOrDefault();
        return new JournalSummary(
            entries.Sum(entry => entry.RealizedSilver),
            entries.Sum(entry => entry.ProjectedSilver),
            entries.Count,
            best?.ItemId ?? "",
            best?.RealizedSilver + best?.ProjectedSilver ?? 0);
    }

    public async Task<int> ExportCsvAsync(string path, JournalFilter filter, CancellationToken cancellationToken = default)
    {
        var entries = await QueryAsync(filter, cancellationToken).ConfigureAwait(false);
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

    public async Task<int> ImportCsvAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path)) return 0;
        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        var imported = 0;
        // Group existence is resolved once for the whole file; all rows of a new
        // multi-leg group are inserted, while an existing group is skipped as a unit.
        var checkedGroups = new Dictionary<string, bool>(StringComparer.Ordinal);
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var fields in ParseCsv(text).Skip(1))
        {
            if (fields.Count < 10 || fields.All(field => field.Length == 0)) continue;
            var timestamp = ParseTimestamp(fields[1]);
            if (timestamp is null) continue;

            // A stable group id lets a re-import of the same row be recognised.
            // Only text columns were passed through CsvOut.Quote; numeric and timestamp
            // columns must keep their leading '-' or '+' verbatim.
            var row = fields.ToArray();
            foreach (var index in new[] { 0, 2, 3, 4, 5, 9 }) row[index] = UnescapeFormula(row[index]);
            var groupId = string.IsNullOrWhiteSpace(row[0])
                ? StableGroupId(row).ToString("N")
                : row[0].Trim();
            // Identical legs are legitimate (the export has no row id). Count them
            // by (group, occurrence) instead of rejecting a repeated row body.
            occurrences.TryGetValue(groupId, out var ordinal);
            occurrences[groupId] = ordinal + 1;
            if (!checkedGroups.TryGetValue(groupId, out var exists))
            {
                exists = await _store.HasGroupAsync(groupId, cancellationToken).ConfigureAwait(false);
                checkedGroups[groupId] = exists;
            }
            if (exists) continue;

            await AddAsync(new JournalEntryInput(
                row[4], timestamp.Value, row[2], row[3], row[5],
                Parse(row[6]), Parse(row[7]), Parse(row[8]), row[9], groupId), cancellationToken)
                .ConfigureAwait(false);
            imported++;
        }
        return imported;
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

    private static double Parse(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : 0;

    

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
