namespace AlbionProfit.App.Common;

/// <summary>
/// RFC 4180 writer with spreadsheet formula-injection defence. Every text field is
/// quoted, embedded quotes doubled, and values that Excel would interpret as a
/// formula are prefixed with a single quote.
/// </summary>
public static class CsvOut
{
    public static bool IsFormulaStart(char c) => c is '=' or '+' or '-' or '@' or '\t' or '\r';

    /// <summary>
    /// True for a value that needs one extra leading quote: a formula, or any run of
    /// leading apostrophes immediately followed by a formula character.
    /// </summary>
    public static bool NeedsEscape(string text)
    {
        if (text.Length == 0) return false;
        if (IsFormulaStart(text[0])) return true;
        var quotes = 0;
        while (quotes < text.Length && text[quotes] == '\'') quotes++;
        return quotes > 0 && quotes < text.Length && IsFormulaStart(text[quotes]);
    }

    public static string Quote(string? value)
    {
        var text = value ?? "";
        if (NeedsEscape(text)) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
