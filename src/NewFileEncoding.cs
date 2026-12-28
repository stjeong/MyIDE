using System.Globalization;
using System.Text;

namespace MyIDE;

// "새 파일 인코딩" of the settings: how the text of a file this program adds is written.
internal static class NewFileEncoding
{
    public const string Default = "UTF-8 (with signature)";

    public static readonly string[] Names =
        ["UTF-8 (without signature)", Default, "UTF-16 (LE)", "UTF-16 (BE)", "ANSI"];

    // The one chosen in the settings.
    public static string Current { get; set; } = Default;

    public static string Known(string? name) =>
        Names.FirstOrDefault(known => known.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? Default;

    // The bytes of a new file with the text: its byte order mark, where the encoding has one, and the text.
    public static byte[] Bytes(string text) => Bytes(text, Current);

    public static byte[] Bytes(string text, string name)
    {
        var encoding = Known(name) switch
        {
            "UTF-8 (without signature)" => new UTF8Encoding(false),
            "UTF-16 (LE)" => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            "UTF-16 (BE)" => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
            "ANSI" => Ansi(),
            _ => (Encoding)new UTF8Encoding(true)
        };
        return [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
    }

    // The code page of Windows for the language in use (949 for Korean).
    private static Encoding Ansi()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
    }
}
