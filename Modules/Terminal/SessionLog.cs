using System.IO;
using System.Text;

namespace MyShell.Modules.Terminal;

internal sealed class SessionLog
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private FileStream? stream;
    private StreamWriter? writer;
    private Decoder? decoder;
    private Encoding? textEncoding;
    private bool paused;
    public string? Path { get; private set; }
    public bool Active => stream is not null;
    public bool Paused => paused;

    public async Task StartAsync(string path, Encoding encoding)
    {
        await gate.WaitAsync();
        try
        {
            if (stream is not null)
                throw new InvalidOperationException("已有日志正在录制。");
            stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read,
                8192, FileOptions.Asynchronous);
            Path = path;
            paused = false;
            if (System.IO.Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
            {
                decoder = encoding.GetDecoder();
                textEncoding = encoding;
                writer = new StreamWriter(stream, new UTF8Encoding(false), 8192, leaveOpen: true);
            }
        }
        finally { gate.Release(); }
    }

    public async Task TogglePauseAsync()
    {
        await gate.WaitAsync();
        try
        {
            paused = !paused;
            if (paused && writer is not null)
            {
                await FlushTextAsync();
                decoder!.Reset();
            }
            if (paused && stream is not null)
                await stream.FlushAsync();
        }
        finally { gate.Release(); }
    }

    public async Task AppendAsync(byte[] buffer, int count)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (paused || stream is null)
                return;
            if (writer is null)
                await stream.WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
            else
            {
                var chars = new char[textEncoding!.GetMaxCharCount(count)];
                int length = decoder!.GetChars(buffer, 0, count, chars, 0);
                await writer.WriteAsync(chars.AsMemory(0, length)).ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    private async Task FlushTextAsync()
    {
        var chars = new char[textEncoding!.GetMaxCharCount(0)];
        int length = decoder!.GetChars([], 0, 0, chars, 0, flush: true);
        await writer!.WriteAsync(chars.AsMemory(0, length)).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                if (writer is not null)
                {
                    try { await FlushTextAsync().ConfigureAwait(false); }
                    finally { await writer.DisposeAsync().ConfigureAwait(false); }
                }
            }
            finally
            {
                try
                {
                    if (stream is not null)
                        await stream.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    stream = null;
                    writer = null;
                    decoder = null;
                    textEncoding = null;
                    paused = false;
                }
            }
        }
        finally { gate.Release(); }
    }
}
