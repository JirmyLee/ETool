using System.Text;

namespace MyShell.Modules.Network;

internal sealed class NetworkTextDecoder(NetworkFormat format)
{
    private readonly Decoder? utf8 = format == NetworkFormat.Utf8 ? Encoding.UTF8.GetDecoder() : null;

    public ReadOnlySpan<char> Decode(ReadOnlySpan<byte> bytes, bool flush)
    {
        if (utf8 is null) return Encoding.Latin1.GetString(bytes);
        var decoded = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length + 3)];
        int length = utf8.GetChars(bytes, decoded, flush);
        return decoded.AsSpan(0, length);
    }
}
