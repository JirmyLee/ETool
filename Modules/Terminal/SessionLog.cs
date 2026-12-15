using System.IO;
using System.Text;

namespace MyShell.Modules.Terminal;

internal sealed record LoggedOutput(byte[] Bytes, string Text, string Timestamp);

internal sealed class SessionLog
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private FileStream? stream;
    private StreamWriter? writer;
    private TerminalTranscript? transcript;
    private bool paused;
    private bool needsBoundary;
    private bool endsInCarriageReturn;

    public string? Path { get; private set; }
    public bool Active => stream is not null;
    public bool Paused => paused;

    public static bool IsText(string path) => System.IO.Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase);

    public async Task StartAsync(string path, string? snapshot = null)
    {
        await gate.WaitAsync();
        try
        {
            if (stream is not null) throw new InvalidOperationException("已有日志正在录制。");
            bool text = IsText(path);
            var file = new FileStream(path, text ? FileMode.OpenOrCreate : FileMode.Append,
                text ? FileAccess.ReadWrite : FileAccess.Write, FileShare.Read, 8192, FileOptions.Asynchronous);
            StreamWriter? textWriter = null;
            try
            {
                int last = -1;
                if (text)
                {
                    if (file.Length > 0)
                    {
                        file.Seek(-1, SeekOrigin.End);
                        last = file.ReadByte();
                    }
                    textWriter = new StreamWriter(file, new UTF8Encoding(false), 8192, leaveOpen: true);
                }

                needsBoundary = last != -1 && last != '\n';
                endsInCarriageReturn = last == '\r';
                if (textWriter is not null && !string.IsNullOrEmpty(snapshot))
                {
                    await WriteTextAsync(textWriter, snapshot);
                    await textWriter.FlushAsync();
                }

                transcript = text ? new TerminalTranscript(string.IsNullOrEmpty(snapshot) || snapshot.EndsWith('\n')) : null;
                writer = textWriter;
                stream = file;
                Path = path;
                paused = false;
            }
            catch
            {
                try { if (textWriter is not null) await textWriter.DisposeAsync(); }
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
            if (stream is null) return;
            if (!paused && writer is not null && transcript is not null)
            {
                await WriteTextAsync(writer, transcript.CompleteLine());
                await writer.FlushAsync();
            }
            paused = !paused;
        }
        finally { gate.Release(); }
    }

    public async Task AppendBatchAsync(IReadOnlyList<LoggedOutput> output, bool timestamps)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (stream is null) return;
            if (writer is not null && transcript is not null)
            {
                foreach (var item in output)
                {
                    string text = transcript.Append(item.Text, timestamps ? item.Timestamp : null, paused);
                    if (!paused) await WriteTextAsync(writer, text).ConfigureAwait(false);
                }
                if (!paused) await writer.FlushAsync().ConfigureAwait(false);
            }
            else if (!paused)
            {
                foreach (var item in output)
                    if (item.Bytes.Length > 0) await stream.WriteAsync(item.Bytes).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    private async Task WriteTextAsync(StreamWriter target, string text)
    {
        if (text.Length == 0) return;
        if (needsBoundary)
        {
            await target.WriteAsync(endsInCarriageReturn ? "\n" : Environment.NewLine).ConfigureAwait(false);
            needsBoundary = false;
        }
        await target.WriteAsync(text).ConfigureAwait(false);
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
                if (writer is not null)
                {
                    try { if (transcript is not null) await WriteTextAsync(writer, transcript.Finish()).ConfigureAwait(false); }
                    finally { await writer.DisposeAsync().ConfigureAwait(false); }
                }
            }
            finally
            {
                try { if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    stream = null;
                    writer = null;
                    transcript = null;
                    paused = false;
                }
            }
        }
        finally { gate.Release(); }
    }
}
