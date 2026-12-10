using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;

namespace MyShell.Modules.Network;

internal enum ReceiveLogRotation { Hourly, Daily, Single }

internal sealed class ReceiveLog
{
    private sealed record Entry(DateTimeOffset Time, string Source, byte[] Bytes);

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
        queue.Writer.TryWrite(new Entry(time, source, bytes));

    public Task StopAsync()
    {
        queue.Writer.TryComplete();
        return completion;
    }

    private async Task WriteAsync(string capture, ReceiveLogRotation rotation, NetworkFormat format)
    {
        StreamWriter? writer = null;
        string? current = null;
        try
        {
            while (await queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                for (int index = 0; index < 128 && queue.Reader.TryRead(out var entry); index++)
                {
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
                        current = suffix;
                    }
                    string stamp = entry.Time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
                    var payload = NetworkPayload.Display(entry.Bytes, format);
                    await writer!.WriteLineAsync($"{stamp}  {entry.Source}  [{entry.Bytes.Length} B]  {payload}")
                        .ConfigureAwait(false);
                }
                if (writer is not null) await writer.FlushAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            queue.Writer.TryComplete();
            if (writer is not null) await writer.DisposeAsync().ConfigureAwait(false);
        }
    }
}
