using System.Globalization;
using System.Text;

namespace AlbionProfit.App.Capture;

/// <summary>
/// Decodes Photon field values: strings as-is, byte arrays as UTF-8 text, and every other
/// type through the invariant culture so numeric ids never become locale-dependent text.
/// </summary>
public static class ValueText
{
    public static string Decode(object? value) => value switch
    {
        null => "",
        string text => text,
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };
}
