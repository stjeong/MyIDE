using System.Globalization;
using System.IO;
using System.Text;

namespace MyIDE;

internal sealed record EditorFile(string Text, Encoding Encoding)
{
    private static readonly Encoding[] BomEncodings =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true),
        new UnicodeEncoding(true, true, true)
    ];

    public static async Task<EditorFile?> ReadAsync(string path) =>
        Decode(await File.ReadAllBytesAsync(path));

    public static EditorFile? Decode(byte[] bytes)
    {
        foreach (var encoding in BomEncodings)
        {
            var preamble = encoding.GetPreamble();
            if (bytes.AsSpan().StartsWith(preamble))
                return Decode(bytes, encoding, preamble.Length);
        }

        var file = Decode(bytes, new UTF8Encoding(false, true), 0);
        if (file is not null)
            return file;

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var legacy = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage,
            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        return Decode(bytes, legacy, 0);
    }

    // A NUL, or control characters all over, is not text. A stray one is (a vertical tab pasted
    // into a document, an escape in a log): such a file opens, and the editor shows it as a box.
    private static bool LooksBinary(string text)
    {
        var controls = 0;
        foreach (var character in text)
        {
            if (character == '\0')
                return true;
            if (char.IsControl(character) && character is not ('\t' or '\r' or '\n' or '\f'))
                controls++;
        }
        return controls > 4 && controls * 100L > text.Length;
    }

    private static EditorFile? Decode(byte[] bytes, Encoding encoding, int offset)
    {
        try
        {
            var value = encoding.GetString(bytes, offset, bytes.Length - offset);
            return LooksBinary(value) ? null : new EditorFile(value, encoding);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
