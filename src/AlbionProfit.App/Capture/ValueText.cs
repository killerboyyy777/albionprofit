using System.Text;

namespace AlbionProfit.App.Capture;

/// <summary>Decodes Photon field values: strings as-is, byte arrays as UTF-8 text.</summary>
public static class ValueText
{
    public static string Decode(object? value) => value switch
    {
        null => "",
        string text => text,
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        _ => value.ToString() ?? ""
    };
}
