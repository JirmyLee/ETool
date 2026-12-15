using MyShell.Modules.Serial;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;
using System.Windows;
using MyShell.Workbench;

namespace MyShell.Modules.Terminal;

internal sealed class TerminalSession : IWorkspacePage
{
    private const int ReadBlockSize = 16 * 1024;
    private const int OutputQueueCapacity = 64;
    private const int OutputBatchSize = 8;
    private sealed record Incoming(byte[] Bytes, string Timestamp);
    private sealed record InputChunk(byte[] Bytes, string? Echo);
    private sealed record TerminalSize(uint Cols, uint Rows);

    private readonly TerminalView terminal;
    private readonly Func<string, string, bool> trust;
    private readonly Func<string, string?> prompt;
    private readonly SessionLog log = new();
    private readonly HashSet<string> loggedTextPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim outputGate = new(1, 1);
    private Task? initialization;
    private CancellationTokenSource? lifetime;
    private Task? running;
    private Channel<InputChunk>? outgoing;
    private TerminalSize size = new(80, 24);
    private string? rendererError;
    private bool disposed;
    public Profile Profile { get; private set; }
    public string Title => Profile.Display;
    public FrameworkElement View => terminal.View;
    public bool ViewReady => terminal.IsReady;
    public bool CanReconnect => !InUse && !terminal.Failed;
    public bool ShowTimestamps { get; private set; }
    public bool InUse => lifetime is not null;
    public bool Online { get; private set; }
    public string? TransferCredential { get; private set; }
    public string Status { get; private set; } = "未连接";
    public string? LogPath => log.Path;
    public bool Recording => log.Active;
    public bool Paused => log.Paused;
    public event Action? Changed;
    public event Action? Focused;
    public event Action? ReconnectRequested;
    public event Action<HighlightRule[]>? HighlightRulesChanged;

    public TerminalSession(Profile profile, Func<string, string, bool> trust, Func<string, string?> prompt,
        string? dataDirectory = null)
    {
        terminal = new TerminalView(dataDirectory);
        Profile = profile;
        this.trust = trust;
        this.prompt = prompt;
        terminal.Input += Input;
        terminal.Focused += () => Focused?.Invoke();
        terminal.ReconnectRequested += () => ReconnectRequested?.Invoke();
        terminal.HighlightRulesChanged += rules => HighlightRulesChanged?.Invoke(rules);
        terminal.Resized += () => Volatile.Write(ref size, new TerminalSize(terminal.Columns, terminal.Rows));
        terminal.RendererFailed += message =>
        {
            rendererError = message;
            lifetime?.Cancel();
            Update(message);
        };
    }

    public void Activate() => terminal.Activate();
    public void ShowSearch() => terminal.ShowSearch();
    public void SetShowTimestamps(bool enabled)
    {
        ShowTimestamps = enabled;
        terminal.SetShowTimestamps(enabled);
    }
    public void SetBackdrop(TerminalBackdrop? backdrop) => terminal.SetBackdrop(backdrop);
    public void EditHighlightRules() => terminal.EditHighlightRules();
    public void SetHighlightRules(HighlightRule[] rules)
    {
        Profile = Profile with { HighlightRules = rules };
        terminal.SetHighlightRules(rules);
    }

    public void Connect(string secret)
    {
        if (!CanReconnect || disposed) return;
        lifetime = new CancellationTokenSource();
        running = RunAsync(secret, lifetime);
    }

    private async Task RunAsync(string secret, CancellationTokenSource source)
    {
        var cancellation = source.Token;
        string end = "连接已关闭";
        ITerminalTransport? transport = null;
        Task? read = null;
        Task? output = null;
        Task? writes = null;
        string? logError = null;
        try
        {
            Update("正在初始化终端…");
            await Task.Yield();
            initialization ??= terminal.InitializeAsync();
            try { await initialization.WaitAsync(cancellation); }
            catch when (initialization.IsFaulted) { initialization = null; throw; }
            Update("正在连接…");
            terminal.ApplySettings(Profile);
            var initialSize = Volatile.Read(ref size);
            transport = await Task.Run<ITerminalTransport>(async () =>
                Profile.Kind == ConnectionKind.Ssh
                    ? await SshTransport.OpenAsync(Profile, secret, trust, prompt, initialSize.Cols, initialSize.Rows, cancellation)
                    : new SerialTransport(Profile), cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!Recording && Profile.AutoLog.Length > 0)
            {
                try { await StartLogFileAsync(Profile.AutoLog, includeHistory: false); }
                catch (Exception ex) { logError = "自动录制失败 · " + ex.Message; }
            }
            cancellation.ThrowIfCancellationRequested();
            outgoing = Channel.CreateBounded<InputChunk>(128);
            var drain = outgoing.Reader;
            writes = Task.Run(() => WriteInputAsync(transport, drain, cancellation));
            Online = true;
            if (Profile.Kind == ConnectionKind.Ssh) TransferCredential = secret;
            terminal.SetConnected(true);
            Update(logError ?? "已连接");
            var incoming = Channel.CreateBounded<Incoming>(new BoundedChannelOptions(OutputQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = true
            });
            read = Task.Run(() => ReadDeviceAsync(transport, incoming.Writer, cancellation));
            output = ConsumeOutputAsync(incoming.Reader, Profile.GetEncoding(), source);
            var finished = await Task.WhenAny(output, writes);
            await finished;
        }
        catch (OperationCanceledException) { end = "已断开"; }
        catch (Exception ex) { end = cancellation.IsCancellationRequested && ex is ObjectDisposedException ? "已断开" : ex.Message; }
        finally
        {
            source.Cancel();
            Online = false;
            TransferCredential = null;
            outgoing?.Writer.TryComplete();
            outgoing = null;
            if (transport is SerialTransport)
            {
                // Serial reads and writes use finite timeouts. Let them exit before closing the handle.
                await AwaitStoppedAsync(read);
                await AwaitStoppedAsync(writes);
            }
            try
            {
                if (transport is not null) await Task.Run(transport.Dispose);
            }
            catch (Exception ex) { end += " · " + ex.Message; }
            if (transport is not SerialTransport)
            {
                await AwaitStoppedAsync(read);
                await AwaitStoppedAsync(writes);
            }
            try { if (output is not null) await output; }
            catch (Exception ex) when (end == "连接已关闭") { end = ex.Message; }
            catch (Exception) { }
            if (rendererError is not null) end = rendererError;
            try { await log.StopAsync(); }
            catch (Exception ex) { end += " · 日志关闭失败 · " + ex.Message; }
            source.Dispose();
            lifetime = null;
            Update(end);
            terminal.SetConnected(false);
        }
    }

    private static async Task AwaitStoppedAsync(Task? task)
    {
        if (task is null) return;
        try { await task; }
        catch (Exception) { }
    }

    private static async Task ReadDeviceAsync(ITerminalTransport transport, ChannelWriter<Incoming> output,
        CancellationToken cancellation)
    {
        Exception? failure = null;
        var buffer = new byte[ReadBlockSize];
        try
        {
            while (await output.WaitToWriteAsync(cancellation).ConfigureAwait(false))
            {
                cancellation.ThrowIfCancellationRequested();
                int count;
                try
                {
                    count = transport is SerialTransport serial
                        ? serial.Read(buffer)
                        : await transport.Stream.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false);
                }
                catch (TimeoutException) when (transport is SerialTransport) { continue; }
                if (count == 0) break;
                // The single producer reserved capacity before reading, so queued output can drain on disconnect.
                output.TryWrite(new Incoming(buffer.AsSpan(0, count).ToArray(), CurrentTimestamp()));
            }
        }
        catch (Exception) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex; }
        finally { output.TryComplete(failure); }
    }

    private async Task ConsumeOutputAsync(ChannelReader<Incoming> input, Encoding encoding, CancellationTokenSource source)
    {
        var decoder = encoding.GetDecoder();
        var chars = new char[encoding.GetMaxCharCount(ReadBlockSize)];
        var batch = new List<LoggedOutput>(OutputBatchSize);

        async Task PublishAsync()
        {
            await outputGate.WaitAsync();
            try
            {
                var chunks = batch.Where(item => item.Text.Length > 0)
                    .Select(item => new TerminalChunk(item.Text, item.Timestamp)).ToArray();
                var logWrite = AppendLogAsync(batch);
                try
                {
                    if (chunks.Length > 0 && terminal.IsReady)
                        await terminal.WriteAsync(chunks);
                }
                catch (Exception ex)
                {
                    rendererError ??= ex.Message;
                    source.Cancel();
                    Update(rendererError);
                }
                finally { await logWrite; }
            }
            finally
            {
                batch.Clear();
                outputGate.Release();
            }
        }

        try
        {
            while (await input.WaitToReadAsync())
            {
                while (batch.Count < OutputBatchSize && input.TryRead(out var packet))
                {
                    string decoded = new(chars, 0, decoder.GetChars(packet.Bytes, 0, packet.Bytes.Length, chars, 0));
                    batch.Add(new LoggedOutput(packet.Bytes, decoded, packet.Timestamp));
                }
                await PublishAsync();
            }
        }
        finally
        {
            string remaining = new(chars, 0, decoder.GetChars([], 0, 0, chars, 0, flush: true));
            if (remaining.Length > 0)
            {
                batch.Add(new LoggedOutput([], remaining, CurrentTimestamp()));
                await PublishAsync();
            }
        }
    }

    private static string CurrentTimestamp() => DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private async Task AppendLogAsync(IReadOnlyList<LoggedOutput> batch)
    {
        try { await log.AppendBatchAsync(batch, ShowTimestamps); }
        catch (Exception ex)
        {
            try { await log.StopAsync(); }
            catch (Exception) { }
            Update("日志写入失败 · " + ex.Message);
        }
    }

    private async Task WriteInputAsync(ITerminalTransport transport, ChannelReader<InputChunk> input, CancellationToken cancellation)
    {
        TerminalSize? previous = null;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        var tick = timer.WaitForNextTickAsync(cancellation).AsTask();
        var available = input.WaitToReadAsync(cancellation).AsTask();
        while (true)
        {
            var finished = await Task.WhenAny(tick, available).ConfigureAwait(false);
            if (finished == available)
            {
                if (!await available.ConfigureAwait(false)) break;
                for (int index = 0; index < 32 && input.TryRead(out var chunk); index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (transport is SerialTransport serial) serial.Write(chunk.Bytes);
                    else await transport.Stream.WriteAsync(chunk.Bytes, cancellation).ConfigureAwait(false);
                    if (chunk.Echo is { } echo)
                        await terminal.View.Dispatcher.InvokeAsync(() => EchoInputAsync(echo, cancellation)).Task.Unwrap()
                            .ConfigureAwait(false);
                }
                if (transport is SshTransport)
                    await transport.Stream.FlushAsync(cancellation).ConfigureAwait(false);
                available = input.WaitToReadAsync(cancellation).AsTask();
            }
            if (tick.IsCompleted)
            {
                if (!await tick.ConfigureAwait(false)) break;
                var current = Volatile.Read(ref size);
                if (current != previous)
                {
                    transport.Resize(current.Cols, current.Rows);
                    previous = current;
                }
                tick = timer.WaitForNextTickAsync(cancellation).AsTask();
            }
        }
    }

    private void Input(string value, bool binary)
    {
        if (!Online || outgoing is null) return;
        if (!binary && Profile.Kind == ConnectionKind.Serial && value == "\r")
            value = Profile.Enter switch { SerialEnter.LF => "\n", SerialEnter.CRLF => "\r\n", _ => "\r" };
        var bytes = binary ? Encoding.Latin1.GetBytes(value) : Profile.GetEncoding().GetBytes(value);
        string? echo = !binary && Profile.Kind == ConnectionKind.Serial && Profile.LocalEcho
            ? (value == "\r" ? "\r\n" : value) : null;
        if (!outgoing.Writer.TryWrite(new InputChunk(bytes, echo)))
            Update("发送队列已满，请等待后重试。");
    }

    private async Task EchoInputAsync(string text, CancellationToken cancellation)
    {
        await outputGate.WaitAsync();
        try
        {
            if (!Online || cancellation.IsCancellationRequested) return;
            string timestamp = CurrentTimestamp();
            await AppendLogAsync([new LoggedOutput([], text, timestamp)]);
            await terminal.WriteAsync([new TerminalChunk(text, timestamp)]);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { Update("本地回显失败 · " + ex.Message); }
        finally { outputGate.Release(); }
    }

    public async Task StartLogAsync(string path)
    {
        await outputGate.WaitAsync();
        try
        {
            if (!Online) return;
            await StartLogFileAsync(path, includeHistory: true);
        }
        finally
        {
            outputGate.Release();
            Changed?.Invoke();
        }
    }

    private async Task StartLogFileAsync(string path, bool includeHistory)
    {
        path = Path.GetFullPath(path);
        bool text = SessionLog.IsText(path);
        string? snapshot = text && includeHistory && (!loggedTextPaths.Contains(path) || !File.Exists(path))
            ? await terminal.ReadLogSnapshotAsync(ShowTimestamps) : null;
        if (includeHistory && (!Online || disposed)) return;
        await log.StartAsync(path, snapshot);
        if (text) loggedTextPaths.Add(path);
    }

    public Task<string?> GetFlushedLogPathAsync() => log.GetFlushedPathAsync();
    public Task ToggleLogAsync() => UpdateLogAsync(log.TogglePauseAsync());
    public Task StopLogAsync() => UpdateLogAsync(log.StopAsync());
    private async Task UpdateLogAsync(Task operation)
    {
        try { await operation; }
        finally { Changed?.Invoke(); }
    }
    private void Update(string status)
    {
        Status = status;
        Changed?.Invoke();
    }

    public async Task DisconnectAsync()
    {
        lifetime?.Cancel();
        if (running is not null) await running;
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        try
        {
            await DisconnectAsync();
            await log.StopAsync();
        }
        finally { terminal.Dispose(); }
    }
}
