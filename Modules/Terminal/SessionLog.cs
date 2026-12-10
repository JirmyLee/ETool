using System.IO;
using System.Text;

namespace MyShell.Modules.Terminal;

internal sealed class SessionLog
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private FileStream? stream;
    private StreamWriter? writer;
    private bool paused;
    private bool atLineStart;
    public string? Path { get; private set; }
    public bool Active => stream is not null;
    public bool Paused => paused;

    public static bool IsText(string path) => System.IO.Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase);

    public async Task StartAsync(string path, string? snapshot = null)
    {
        await gate.WaitAsync();
        try
        {
            if (stream is not null)
                throw new InvalidOperationException("已有日志正在录制。");
            var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read,
                8192, FileOptions.Asynchronous);
            StreamWriter? text = null;
            try
            {
                if (IsText(path))
                {
                    text = new StreamWriter(file, new UTF8Encoding(false), 8192, leaveOpen: true);
                    if (!string.IsNullOrEmpty(snapshot))
                    {
                        if (file.Length > 0) await text.WriteLineAsync();
                        await text.WriteAsync(snapshot);
                        await text.FlushAsync();
                    }
                }
                writer = text;
                stream = file;
                Path = path;
                paused = false;
                atLineStart = string.IsNullOrEmpty(snapshot) || snapshot.EndsWith('\n');
            }
            catch
            {
                try { if (text is not null) await text.DisposeAsync(); }
                finally { await file.DisposeAsync(); }
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public async Task TogglePauseAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (stream is not null) paused = !paused;
        }
        finally { gate.Release(); }
    }

    public async Task AppendAsync(ReadOnlyMemory<byte> bytes, string text, string? timestamp)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (paused || stream is null)
                return;
            if (writer is not null)
            {
                if (text.Length == 0) return;
                await writer.WriteAsync(FormatText(text, timestamp)).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            else if (!bytes.IsEmpty)
            {
                await stream.WriteAsync(bytes).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    private string FormatText(string text, string? timestamp)
    {
        if (timestamp is null)
        {
            int lastNewline = text.LastIndexOf('\n');
            atLineStart = (atLineStart || lastNewline >= 0) && text.AsSpan(lastNewline + 1).Trim('\r').IsEmpty;
            return text;
        }

        var result = new StringBuilder(text.Length);
        int start = 0;
        while (start < text.Length)
        {
            int newline = text.IndexOf('\n', start);
            int end = newline < 0 ? text.Length : newline;
            if (atLineStart && !text.AsSpan(start, end - start).Trim('\r').IsEmpty)
            {
                result.Append('[').Append(timestamp).Append("] ");
                atLineStart = false;
            }
            if (newline >= 0)
            {
                end++;
                atLineStart = true;
            }
            result.Append(text, start, end - start);
            start = end;
        }
        return result.ToString();
    }

    public async Task<string?> GetFlushedPathAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (writer is not null) await writer.FlushAsync().ConfigureAwait(false);
            else if (stream is not null) await stream.FlushAsync().ConfigureAwait(false);
            return Path;
        }
        finally { gate.Release(); }
    }

    public async Task StopAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                if (writer is not null) await writer.DisposeAsync().ConfigureAwait(false);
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
                    paused = false;
                }
            }
        }
        finally { gate.Release(); }
    }
}
