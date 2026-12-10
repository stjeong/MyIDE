using System.Text;

namespace MyIDE;

internal static class HexDump
{
    private const int Width = 16;

    // One line per 16 bytes: the offset, the bytes in hex, and the printable ASCII characters.
    // Every line starts with its offset, so a line comparison of two dumps compares equal offsets.
    public static string Format(byte[] bytes)
    {
        const string digits = "0123456789ABCDEF";
        var text = new StringBuilder(bytes.Length / Width * 80 + 80);
        for (var start = 0; start < bytes.Length; start += Width)
        {
            if (start > 0)
                text.Append((char)10);
            text.Append(start.ToString("X8")).Append("  ");
            var count = Math.Min(Width, bytes.Length - start);
            for (var index = 0; index < Width; index++)
            {
                if (index < count)
                    text.Append(digits[bytes[start + index] >> 4]).Append(digits[bytes[start + index] & 15]);
                else
                    text.Append("  ");
                text.Append(index == Width / 2 - 1 ? "  " : " ");
            }
            text.Append(' ');
            for (var index = 0; index < count; index++)
            {
                var value = bytes[start + index];
                text.Append(value is >= 0x20 and < 0x7F ? (char)value : '.');
            }
        }
        return text.ToString();
    }
}
