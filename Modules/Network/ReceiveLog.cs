using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;

namespace MyShell.Modules.Network;

internal enum ReceiveLogRotation { Hourly, Daily, Single }

internal sealed class ReceiveLog
{
    private sealed record Entry(DateTimeOffset Time, string Source, byte[] Bytes, long? StreamId,
        bool Peer = false, bool EndsStream = false);

    private readonly Channel<Entry> queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(4096)
    {
        SingleReader = true,
        SingleWriter = true
    });

    public Task Completion { get; }
    public string DirectoryPath { get; }

    public ReceiveLog(string directory, ReceiveLogRotation rotation, NetworkFormat format)
    {
        DirectoryPath = directory;
        var capture = $"RX-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        Completion = Task.Run(() => WriteAsync(capture, rotation, format));
    }

    public bool AppendBlock(DateTimeOffset time, string source, byte[] bytes, long? streamId, bool peer = false) =>
        queue.Writer.TryWrite(new Entry(time, source, bytes, streamId, peer));

    public bool EndStream(long streamId) =>
        queue.Writer.TryWrite(new Entry(default, "", [], streamId, EndsStream: true));

    public Task StopAsync()
    {
        queue.Writer.TryComplete();
        return Completion;
    }

    private async Task WriteAsync(string capture, ReceiveLogRotation rotation, NetworkFormat format)
    {
        using var files = new CaptureFiles(DirectoryPath, capture);
        var streams = new Dictionary<long, CaptureStream>();
        try
        {
            while (await queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                for (int index = 0; index < 128 && queue.Reader.TryRead(out var entry); index++)
                {
                    if (entry.EndsStream)
                    {
                        if (streams.Remove(entry.StreamId!.Value, out var ended))
                        {
                            Finish(files, ended);
                            if (ended.Group.Length > 0) files.Close(ended.Group);
                        }
                        continue;
                    }

                    string suffix = rotation switch
                    {
                        ReceiveLogRotation.Hourly => entry.Time.ToString("_yyyyMMdd-HH'-00'", CultureInfo.InvariantCulture),
                        ReceiveLogRotation.Daily => entry.Time.ToString("_yyyyMMdd", CultureInfo.InvariantCulture),
                        _ => ""
                    };
                    if (format == NetworkFormat.Hex)
                    {
                        string stamp = entry.Time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
                        files.Open("", suffix).WriteLine($"{stamp}  {entry.Source}  [{entry.Bytes.Length} B]  {NetworkPayload.DisplayHex(entry.Bytes)}");
                    }
                    else
                    {
                        long? id = entry.StreamId;
                        if (id is null)
                        {
                            var decoder = new NetworkTextDecoder(format);
                            WriteText(files.Open("", suffix), decoder.Decode(entry.Bytes, flush: true), format);
                            continue;
                        }
                        if (!streams.TryGetValue(id.Value, out var stream))
                        {
                            string group = entry.Peer ? $"_peer-{id.Value}-{FileSegment(entry.Source)}" : "";
                            streams.Add(id.Value, stream = new CaptureStream(format, group));
                        }
                        stream.Suffix = suffix;
                        WriteText(files.Open(stream.Group, suffix), stream.Decoder.Decode(entry.Bytes, flush: false), format);
                    }
                }
                files.Flush();
            }

            foreach (var stream in streams.Values) Finish(files, stream);
        }
        finally { queue.Writer.TryComplete(); }
    }

    private static string FileSegment(string endpoint) =>
        string.Concat(endpoint.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_'));

    private sealed class CaptureStream(NetworkFormat format, string group)
    {
        public NetworkTextDecoder Decoder { get; } = new(format);
        public NetworkFormat Format { get; } = format;
        public string Group { get; } = group;
        public string Suffix { get; set; } = "";
    }

    private static void Finish(CaptureFiles files, CaptureStream stream)
    {
        var remaining = stream.Decoder.Decode([], flush: true);
        if (!remaining.IsEmpty)
            WriteText(files.Open(stream.Group, stream.Suffix), remaining, stream.Format);
    }

    private static void WriteText(StreamWriter writer, ReadOnlySpan<char> text, NetworkFormat format)
    {
        // Preserve original CR and LF. Escape other control characters in the same way as the display.
        int start = 0;
        for (int index = 0; index < text.Length; index++)
        {
            if (!NetworkPayload.ShouldEscape(text[index], format) || text[index] is '\r' or '\n') continue;
            writer.Write(text[start..index]);
            writer.Write(NetworkPayload.Escape(text[index]));
            start = index + 1;
        }
        writer.Write(text[start..]);
    }

    private sealed class CaptureFiles(string directory, string capture) : IDisposable
    {
        private readonly Dictionary<string, (string Suffix, StreamWriter Writer)> open = new();
        private readonly HashSet<StreamWriter> dirty = new();

        public StreamWriter Open(string group, string suffix)
        {
            if (!open.TryGetValue(group, out var file) || file.Suffix != suffix)
            {
                Close(group);
                string path = Path.Combine(directory, capture + group + suffix + ".txt");
                file = (suffix, new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read),
                    new UTF8Encoding(false)));
                open.Add(group, file);
            }
            dirty.Add(file.Writer);
            return file.Writer;
        }

        public void Flush()
        {
            foreach (var writer in dirty) writer.Flush();
            dirty.Clear();
        }

        public void Close(string group)
        {
            if (!open.Remove(group, out var file)) return;
            dirty.Remove(file.Writer);
            file.Writer.Dispose();
        }

        public void Dispose()
        {
            Exception? failure = null;
            foreach (var group in open.Keys.ToArray())
            {
                try { Close(group); }
                catch (IOException ex) { failure ??= ex; }
            }
            if (failure is not null) throw failure;
        }
    }
}
