using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text;

namespace MyShell.Modules.Network;

internal sealed record NetworkLogPacket(DateTimeOffset Time, bool Sent, string Address, byte[] Bytes, long? StreamId);

internal sealed class NetworkLogRows : ObservableCollection<string>
{
    private bool batching;

    public void Batch(Action update)
    {
        batching = true;
        try { update(); }
        finally
        {
            batching = false;
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    public void RemoveFirst(int count)
    {
        // ObservableCollection uses a List<T> for Items. Remove the entire range with one shift.
        var rows = (List<string>)Items;
        if (batching) rows.RemoveRange(0, count);
        else Batch(() => rows.RemoveRange(0, count));
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (!batching) base.OnPropertyChanged(e);
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (!batching) base.OnCollectionChanged(e);
    }
}

internal sealed class NetworkLogDisplay(NetworkLogRows lines, int maxLines)
{
    private const int MaxLineLength = 4096;
    private readonly Dictionary<long, TextStream> streams = new();
    private NetworkFormat format;
    private bool showTimestamp;
    private long firstRow;

    private sealed class TextStream(NetworkFormat format)
    {
        public NetworkTextDecoder Decoder { get; } = new(format);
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
            AddRow($"{Prefix(packet)}[{packet.Bytes.Length} B]  {NetworkPayload.DisplayHex(packet.Bytes)}");
            return;
        }

        TextStream stream;
        if (packet.StreamId is { } id)
        {
            if (!streams.TryGetValue(id, out var existing))
                streams.Add(id, stream = new TextStream(format));
            else
                stream = existing;
        }
        else
            stream = new TextStream(format);

        stream.LastPacket = packet;
        AppendBytes(stream, packet, flush: packet.StreamId is null);
    }

    public void PrimeStream(long id, ReadOnlySpan<byte> prefix)
    {
        if (format == NetworkFormat.Hex || prefix.IsEmpty) return;
        var stream = new TextStream(format);
        _ = stream.Decoder.Decode(prefix, flush: false);
        stream.SkipLineFeed = prefix[^1] == (byte)'\r';
        streams.Add(id, stream);
    }

    public void EndStream(long id)
    {
        if (streams.Remove(id, out var stream) && stream.LastPacket is { } packet)
            AppendBytes(stream, packet with { Bytes = [] }, flush: true);
    }

    private void AppendBytes(TextStream stream, NetworkLogPacket packet, bool flush) =>
        AppendCharacters(stream, packet, stream.Decoder.Decode(packet.Bytes, flush));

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
        if (lines.Count >= maxLines)
        {
            int trim = Math.Max(1, maxLines / 10);
            lines.RemoveFirst(trim);
            firstRow += trim;
        }
        lines.Add(line);
        return row;
    }

    private string Prefix(NetworkLogPacket packet) =>
        $"{(showTimestamp ? packet.Time.ToString("HH:mm:ss.fff") + "  " : "")}" +
        $"{(packet.Sent ? "TX →" : "RX ←")} {packet.Address}  ";
}
