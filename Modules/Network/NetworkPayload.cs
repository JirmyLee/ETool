using System.Globalization;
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

    public static string Display(ReadOnlySpan<byte> bytes, NetworkFormat format)
    {
        var result = new StringBuilder();
        if (format == NetworkFormat.Ascii)
        {
            foreach (byte value in bytes)
            {
                if (value is >= 32 and < 127 && value != '\\') result.Append((char)value);
                else AppendEscaped(result, (char)value);
            }
        }
        else if (format == NetworkFormat.Utf8)
        {
            // Receive capture is a byte-block log. Keep a reversible record even when
            // a block begins or ends in the middle of a UTF-8 character.
            while (!bytes.IsEmpty)
            {
                if (Rune.DecodeFromUtf8(bytes, out Rune value, out int length) != System.Buffers.OperationStatus.Done)
                {
                    result.Append($"\\x{bytes[0]:X2}");
                    bytes = bytes[1..];
                    continue;
                }
                if (Rune.IsControl(value) || value.Value == '\\') AppendEscaped(result, (char)value.Value);
                else result.Append(value.ToString());
                bytes = bytes[length..];
            }
        }
        else
        {
            foreach (byte value in bytes)
            {
                if (result.Length > 0) result.Append(' ');
                result.Append(value.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
        return result.ToString();
    }

    public static void AppendText(StringBuilder result, ReadOnlySpan<char> text, NetworkFormat format)
    {
        foreach (char value in text)
        {
            if ((char.IsControl(value) && value != '\t') || (format == NetworkFormat.Ascii && value > 127))
                AppendEscaped(result, value);
            else
                result.Append(value);
        }
    }

    private static void AppendEscaped(StringBuilder result, char value) => result.Append(value switch
    {
        '\r' => @"\r", '\n' => @"\n", '\t' => @"\t", '\\' => @"\\",
        _ => value <= 255 ? $"\\x{(int)value:X2}" : $"\\u{(int)value:X4}"
    });
}
