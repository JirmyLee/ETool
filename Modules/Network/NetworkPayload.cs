using System.Text;

namespace MyShell.Modules.Network;

internal enum NetworkFormat { Ascii, Hex, Utf8 }

internal static class NetworkPayload
{
    private static readonly Encoding Ascii = Encoding.GetEncoding("us-ascii",
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static byte[] Parse(string text, NetworkFormat format, bool newline)
    {
        byte[] bytes;
        if (format == NetworkFormat.Hex)
        {
            var digits = new StringBuilder(text.Length);
            foreach (var character in text)
            {
                if (char.IsWhiteSpace(character) || character is ',' or '-') continue;
                if (!char.IsAsciiHexDigit(character)) throw new FormatException("HEX 仅接受 0–9、A–F 及空格、逗号或短横线。");
                digits.Append(character);
            }
            if (digits.Length % 2 != 0) throw new FormatException("HEX 每个字节需要两位，例如 FF 0D 0A。");
            bytes = Convert.FromHexString(digits.ToString());
        }
        else
        {
            try { bytes = (format == NetworkFormat.Utf8 ? Utf8 : Ascii).GetBytes(text); }
            catch (EncoderFallbackException)
            {
                throw new FormatException(format == NetworkFormat.Ascii ? "ASCII 无法编码这段文本。可切换为 UTF-8。" : "文本含有无效字符。");
            }
        }

        if (newline) return [.. bytes, 13, 10];
        if (bytes.Length == 0) throw new FormatException("请输入要发送的数据。");
        return bytes;
    }

    public static string DisplayHex(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return "";
        return string.Create(bytes.Length * 3 - 1, bytes, static (output, data) =>
        {
            const string digits = "0123456789ABCDEF";
            int index = 0;
            foreach (byte value in data)
            {
                if (index > 0) output[index++] = ' ';
                output[index++] = digits[value >> 4];
                output[index++] = digits[value & 15];
            }
        });
    }

    public static void AppendText(StringBuilder result, ReadOnlySpan<char> text, NetworkFormat format)
    {
        foreach (char value in text)
        {
            if (ShouldEscape(value, format))
                result.Append(Escape(value));
            else
                result.Append(value);
        }
    }

    public static bool ShouldEscape(char value, NetworkFormat format) =>
        (char.IsControl(value) && value != '\t') || (format == NetworkFormat.Ascii && value > 127);

    public static string Escape(char value) => value switch
    {
        '\r' => @"\r", '\n' => @"\n", '\t' => @"\t", '\\' => @"\\",
        _ => value <= 255 ? $"\\x{(int)value:X2}" : $"\\u{(int)value:X4}"
    };
}
