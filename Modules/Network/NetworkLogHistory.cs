namespace MyShell.Modules.Network;

internal sealed class NetworkLogHistory(int maxPackets, int maxBytes)
{
    private sealed class StreamWindow
    {
        public int Retained { get; set; }
        public bool Ended { get; set; }
        public byte[] Prefix { get; set; } = [];
    }

    private readonly Queue<NetworkLogPacket> packets = new();
    private readonly Dictionary<long, StreamWindow> streams = new();
    private long bytes;

    public void Append(NetworkLogPacket packet)
    {
        if (packet.StreamId is { } id)
        {
            if (!streams.TryGetValue(id, out var stream)) streams[id] = stream = new StreamWindow();
            stream.Retained++;
        }

        packets.Enqueue(packet);
        bytes += packet.Bytes.Length;
        while (packets.Count > 1 && (packets.Count > maxPackets || bytes > maxBytes))
        {
            var removed = packets.Dequeue();
            bytes -= removed.Bytes.Length;
            if (removed.StreamId is not { } streamId) continue;
            var stream = streams[streamId];
            stream.Retained--;
            if (stream.Ended && stream.Retained == 0) streams.Remove(streamId);
            else CarryTail(stream, removed.Bytes);
        }
    }

    public void EndStream(long id)
    {
        if (!streams.TryGetValue(id, out var stream)) return;
        if (stream.Retained == 0) streams.Remove(id);
        else stream.Ended = true;
    }

    public void Replay(NetworkLogDisplay display)
    {
        foreach (var (id, stream) in streams)
            if (stream.Prefix.Length > 0) display.PrimeStream(id, stream.Prefix);
        foreach (var packet in packets) display.Append(packet);
        foreach (var (id, stream) in streams)
            if (stream.Ended) display.EndStream(id);
    }

    public void Clear()
    {
        packets.Clear();
        streams.Clear();
        bytes = 0;
    }

    private static void CarryTail(StreamWindow stream, ReadOnlySpan<byte> removed)
    {
        if (removed.IsEmpty) return;
        // An incomplete UTF-8 character has at most three pending bytes. The same tail preserves split CRLF.
        const int carry = 3;
        if (removed.Length >= carry)
        {
            stream.Prefix = removed[^carry..].ToArray();
            return;
        }
        var previous = stream.Prefix.AsSpan();
        int keep = Math.Min(previous.Length, carry - removed.Length);
        var next = new byte[keep + removed.Length];
        previous[^keep..].CopyTo(next);
        removed.CopyTo(next.AsSpan(keep));
        stream.Prefix = next;
    }
}
