namespace AlbionProfit.App.Common;

/// <summary>
/// RFC 4180 writer with spreadsheet formula-injection defence. Every text field is
/// quoted, embedded quotes doubled, and values that Excel would interpret as a
/// formula are prefixed with a single quote.
/// </summary>
public static class CsvOut
{
    public static bool IsFormulaStart(char c) => c is '=' or '+' or '-' or '@' or '\t' or '\r';

    public static string Quote(string? value)
    {
        var text = value ?? "";
        var prefix = text.Length > 0 && IsFormulaStart(text[0]);
        // A stored apostrophe immediately before a formula character must also be
        // escaped, otherwise import would mistake it for our own prefix.
        var doubleQuote = text.Length > 1 && text[0] == '\'' && IsFormulaStart(text[1]);
        if (prefix || doubleQuote) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
