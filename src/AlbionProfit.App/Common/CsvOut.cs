namespace AlbionProfit.App.Common;

/// <summary>
/// RFC 4180 writer with spreadsheet formula-injection defence. Every text field is
/// quoted, embedded quotes doubled, and values that Excel would interpret as a
/// formula are prefixed with a single quote.
/// </summary>
public static class CsvOut
{
    public static string Quote(string? value)
    {
        var text = value ?? "";
        if (text.Length > 0 && (text[0] is '=' or '+' or '-' or '@' or '\t' or '\r'))
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
