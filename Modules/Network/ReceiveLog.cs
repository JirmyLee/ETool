using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;

namespace MyShell.Modules.Network;

internal enum ReceiveLogRotation { Hourly, Daily, Single }

internal sealed class ReceiveLog
{
    private sealed record Entry(DateTimeOffset Time, string Source, byte[] Bytes, long? StreamId, bool EndsStream = false);

    private readonly Channel<Entry> queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(4096)
    {
        SingleReader = true,
        SingleWriter = true
    });
    private readonly Task completion;
    public Task Completion => completion;
    public string DirectoryPath { get; }

    public ReceiveLog(string directory, ReceiveLogRotation rotation, NetworkFormat format)
    {
        DirectoryPath = directory;
        var capture = $"RX-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        completion = Task.Run(() => WriteAsync(capture, rotation, format));
    }

    public bool Append(DateTimeOffset time, string source, byte[] bytes) =>
        AppendBlock(time, source, bytes, null);

    public bool AppendBlock(DateTimeOffset time, string source, byte[] bytes, long? streamId) =>
        queue.Writer.TryWrite(new Entry(time, source, bytes, streamId));

    public bool EndStream(long streamId) =>
        queue.Writer.TryWrite(new Entry(default, "", [], streamId, EndsStream: true));

    public Task StopAsync()
    {
        queue.Writer.TryComplete();
        return completion;
    }

    private async Task WriteAsync(string capture, ReceiveLogRotation rotation, NetworkFormat format)
    {
        StreamWriter? writer = null;
        string? current = null;
        var text = format == NetworkFormat.Hex ? null : new CaptureText(format);
        try
        {
            while (await queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                for (int index = 0; index < 128 && queue.Reader.TryRead(out var entry); index++)
                {
                    if (entry.EndsStream)
                    {
                        if (text is not null && writer is not null)
                            await writer.WriteAsync(text.FinishStream(entry.StreamId!.Value)).ConfigureAwait(false);
                        continue;
                    }
                    string suffix = rotation switch
                    {
                        ReceiveLogRotation.Hourly => entry.Time.ToString("_yyyyMMdd-HH'-00'", CultureInfo.InvariantCulture),
                        ReceiveLogRotation.Daily => entry.Time.ToString("_yyyyMMdd", CultureInfo.InvariantCulture),
                        _ => ""
                    };
                    if (current != suffix)
                    {
                        var previous = writer;
                        writer = null;
                        if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
                        var path = Path.Combine(DirectoryPath, capture + suffix + ".txt");
                        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read,
                            8192, FileOptions.Asynchronous);
                        writer = new StreamWriter(stream, new UTF8Encoding(false));
                        text?.BeginFile();
                        current = suffix;
                    }
                    if (text is not null)
                        await writer!.WriteAsync(text.Append(entry)).ConfigureAwait(false);
                    else
                    {
                        string stamp = entry.Time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
                        var payload = NetworkPayload.DisplayHex(entry.Bytes);
                        await writer!.WriteLineAsync($"{stamp}  {entry.Source}  [{entry.Bytes.Length} B]  {payload}")
                            .ConfigureAwait(false);
                    }
                }
                if (writer is not null) await writer.FlushAsync().ConfigureAwait(false);
            }
            if (text is not null && writer is not null)
                foreach (string remainder in text.Finish())
                    await writer.WriteAsync(remainder).ConfigureAwait(false);
        }
        finally
        {
            queue.Writer.TryComplete();
            if (writer is not null) await writer.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class CaptureText(NetworkFormat format)
    {
        private readonly Dictionary<long, TextStream> streams = new();
        private long? lastStream;
        private bool atLineStart = true;

        private sealed class TextStream(NetworkFormat format)
        {
            public NetworkTextDecoder Decoder { get; } = new(format);
            public bool SkipLineFeed { get; set; }
        }

        public void BeginFile() => atLineStart = true;

        public string Append(Entry entry)
        {
            if (entry.StreamId is not { } id)
            {
                var datagram = new TextStream(format);
                return Render(datagram, null, datagram.Decoder.Decode(entry.Bytes, flush: true));
            }
            if (!streams.TryGetValue(id, out var stream))
                streams.Add(id, stream = new TextStream(format));
            return Render(stream, id, stream.Decoder.Decode(entry.Bytes, flush: false));
        }

        public string FinishStream(long id) => streams.Remove(id, out var stream)
            ? Render(stream, id, stream.Decoder.Decode([], flush: true))
            : "";

        public IEnumerable<string> Finish()
        {
            foreach (var (id, stream) in streams)
                yield return Render(stream, id, stream.Decoder.Decode([], flush: true));
        }

        private string Render(TextStream stream, long? id, ReadOnlySpan<char> chars)
        {
            if (chars.IsEmpty) return "";
            if (stream.SkipLineFeed)
            {
                stream.SkipLineFeed = false;
                if (chars[0] == '\n') chars = chars[1..];
                if (chars.IsEmpty) return "";
            }

            var output = new StringBuilder(chars.Length);
            if (!atLineStart && lastStream != id)
                output.AppendLine();
            lastStream = id;

            while (!chars.IsEmpty)
            {
                int newline = chars.IndexOfAny('\r', '\n');
                int length = newline < 0 ? chars.Length : newline;
                NetworkPayload.AppendText(output, chars[..length], format);
                if (newline < 0)
                {
                    atLineStart = false;
                    break;
                }
                bool hasCarriageReturn = chars[newline] == '\r';
                chars = chars[(newline + 1)..];
                if (hasCarriageReturn && !chars.IsEmpty && chars[0] == '\n') chars = chars[1..];
                else if (hasCarriageReturn && chars.IsEmpty) stream.SkipLineFeed = true;
                output.AppendLine();
                atLineStart = true;
            }
            if (id is null && !atLineStart)
            {
                output.AppendLine();
                atLineStart = true;
            }
            return output.ToString();
        }
    }
}
