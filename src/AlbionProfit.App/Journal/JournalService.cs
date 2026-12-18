using System.Globalization;
using System.Text;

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
                break;
            case JournalPeriod.Year:
                if (int.TryParse(filter.Key, out var parsedYear)) year = parsedYear;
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

    public async Task ExportCsvAsync(string path, JournalFilter filter, CancellationToken cancellationToken = default)
    {
        var entries = await QueryAsync(filter, cancellationToken).ConfigureAwait(false);
        await using var writer = new StreamWriter(path, false, Encoding.UTF8);
        await writer.WriteLineAsync("group_id,timestamp_utc,character,session,kind,item,qty,realized,projected,notes");
        foreach (var entry in entries)
        {
            await writer.WriteLineAsync(string.Join(",", new[]
            {
                Escape(entry.GroupId),
                entry.Timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                Escape(entry.CharacterId), Escape(entry.SessionId), Escape(entry.Kind), Escape(entry.ItemId),
                entry.Quantity.ToString("R", CultureInfo.InvariantCulture),
                entry.RealizedSilver.ToString("R", CultureInfo.InvariantCulture),
                entry.ProjectedSilver.ToString("R", CultureInfo.InvariantCulture),
                Escape(entry.Notes)
            }));
        }
    }

    public async Task<int> ImportCsvAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path)) return 0;
        var lines = await File.ReadAllLinesAsync(path, cancellationToken).ConfigureAwait(false);
        var imported = 0;
        foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
        {
            var fields = Split(line);
            if (fields.Count < 10) continue;
            if (!DateTimeOffset.TryParse(fields[1], CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal, out var timestamp)) continue;
            await AddAsync(new JournalEntryInput(
                fields[4], timestamp, fields[2], fields[3], fields[5],
                Parse(fields[6]), Parse(fields[7]), Parse(fields[8]), fields[9],
                string.IsNullOrWhiteSpace(fields[0]) ? Guid.NewGuid().ToString("N") : fields[0]), cancellationToken)
                .ConfigureAwait(false);
            imported++;
        }
        return imported;
    }

    private static double Parse(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : 0;

    private static string Escape(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;

    private static List<string> Split(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                }
                else quoted = !quoted;
            }
            else if (character == ',' && !quoted)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else current.Append(character);
        }
        result.Add(current.ToString());
        return result;
    }
}
