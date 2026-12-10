using System.Collections.ObjectModel;
using System.Text;

namespace MyShell.Modules.Network;

internal sealed record NetworkLogPacket(DateTimeOffset Time, bool Sent, string Address, byte[] Bytes, long? StreamId);

internal sealed class NetworkLogDisplay(ObservableCollection<string> lines, int maxLines)
{
    private const int MaxLineLength = 4096;
    private readonly Dictionary<long, TextStream> streams = new();
    private NetworkFormat format;
    private bool showTimestamp;
    private long firstRow;

    private sealed class TextStream(Decoder? decoder)
    {
        public Decoder? Decoder { get; } = decoder;
        public StringBuilder Text { get; } = new();
        public long Row { get; set; } = -1;
        public string Prefix { get; set; } = "";
        public bool SkipLineFeed { get; set; }
        public NetworkLogPacket? LastPacket { get; set; }
    }

    public void Reset(NetworkFormat newFormat, bool timestamp)
    {
        streams.Clear();
        lines.Clear();
        firstRow = 0;
        format = newFormat;
        showTimestamp = timestamp;
    }

    public void Append(NetworkLogPacket packet)
    {
        if (format == NetworkFormat.Hex || packet.Bytes.Length == 0)
        {
            AddRow($"{Prefix(packet)}[{packet.Bytes.Length} B]  {NetworkPayload.Display(packet.Bytes, format)}");
            return;
        }

        TextStream stream;
        if (packet.StreamId is { } id)
        {
            if (!streams.TryGetValue(id, out var existing))
                streams.Add(id, stream = CreateStream());
            else
                stream = existing;
        }
        else
            stream = CreateStream();

        stream.LastPacket = packet;
        AppendBytes(stream, packet, flush: packet.StreamId is null);
    }

    public void EndStream(long id)
    {
        if (streams.Remove(id, out var stream) && stream.LastPacket is { } packet)
            AppendBytes(stream, packet with { Bytes = [] }, flush: true);
    }

    private TextStream CreateStream() => new(format == NetworkFormat.Utf8 ? Encoding.UTF8.GetDecoder() : null);

    private void AppendBytes(TextStream stream, NetworkLogPacket packet, bool flush)
    {
        if (stream.Decoder is { } decoder)
        {
            var decoded = new char[Encoding.UTF8.GetMaxCharCount(packet.Bytes.Length + 3)];
            int length = decoder.GetChars(packet.Bytes.AsSpan(), decoded, flush);
            AppendCharacters(stream, packet, decoded.AsSpan(0, length));
        }
        else if (packet.Bytes.Length > 0)
            AppendCharacters(stream, packet, Encoding.Latin1.GetString(packet.Bytes));
    }

    private void AppendCharacters(TextStream stream, NetworkLogPacket packet, ReadOnlySpan<char> chars)
    {
        while (!chars.IsEmpty)
        {
            if (stream.SkipLineFeed)
            {
                stream.SkipLineFeed = false;
                if (chars[0] == '\n')
                {
                    chars = chars[1..];
                    continue;
                }
            }

            int end = chars.IndexOfAny('\r', '\n');
            int available = end < 0 ? chars.Length : end;
            bool newRow = stream.Row < firstRow;
            if (newRow)
            {
                stream.Text.Clear();
                stream.Prefix = Prefix(packet);
            }

            int count = Math.Min(available, Math.Max(0, MaxLineLength - stream.Text.Length));
            if (count > 0 && count < available && char.IsHighSurrogate(chars[count - 1])) count--;
            NetworkPayload.AppendText(stream.Text, chars[..count], format);
            chars = chars[count..];
            if (newRow)
                stream.Row = AddRow(stream.Prefix + stream.Text);
            else if (count > 0)
                lines[(int)(stream.Row - firstRow)] = stream.Prefix + stream.Text;

            if (count < available)
            {
                stream.Row = -1;
                continue;
            }
            if (end < 0) break;
            stream.Row = -1;
            stream.SkipLineFeed = chars[0] == '\r';
            chars = chars[1..];
        }
    }

    private long AddRow(string line)
    {
        long row = firstRow + lines.Count;
        lines.Add(line);
        if (lines.Count > maxLines)
        {
            lines.RemoveAt(0);
            firstRow++;
        }
        return row;
    }

    private string Prefix(NetworkLogPacket packet) =>
        $"{(showTimestamp ? packet.Time.ToString("HH:mm:ss.fff") + "  " : "")}" +
        $"{(packet.Sent ? "TX →" : "RX ←")} {packet.Address}  ";
}
