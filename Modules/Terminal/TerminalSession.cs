using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;
using System.Windows;
using MyShell.Workbench;

namespace MyShell.Modules.Terminal;

internal sealed class TerminalSession : IWorkspacePage
{
    private readonly TerminalView terminal = new();
    private readonly Func<string, string, bool> trust;
    private readonly Func<string, string?> prompt;
    private readonly SessionLog log = new();
    private readonly SemaphoreSlim outputGate = new(1, 1);
    private Task? initialization;
    private CancellationTokenSource? lifetime;
    private Task? running;
    private Channel<byte[]>? outgoing;
    private (uint Cols, uint Rows) size = (80, 24);
    private bool disposed;
    public Profile Profile { get; private set; }
    public string Title => Profile.Display;
    public FrameworkElement View => terminal.View;
    public bool ViewReady => terminal.IsReady;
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

    public TerminalSession(Profile profile, Func<string, string, bool> trust, Func<string, string?> prompt)
    {
        Profile = profile;
        this.trust = trust;
        this.prompt = prompt;
        terminal.Input += Input;
        terminal.Focused += () => Focused?.Invoke();
        terminal.ReconnectRequested += () => ReconnectRequested?.Invoke();
        terminal.HighlightRulesChanged += rules => HighlightRulesChanged?.Invoke(rules);
        terminal.Resized += () => size = (terminal.Columns, terminal.Rows);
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
    public void ClearScreen() => terminal.ClearScreen();

    public void Connect(string secret)
    {
        if (InUse || disposed) return;
        lifetime = new CancellationTokenSource();
        running = RunAsync(secret, lifetime);
    }

    private async Task RunAsync(string secret, CancellationTokenSource source)
    {
        var cancellation = source.Token;
        string end = "连接已关闭";
        ITerminalTransport? transport = null;
        Task? read = null;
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
            Changed?.Invoke();
            terminal.ApplySettings(Profile);
            var initialSize = size;
            transport = await Task.Run<ITerminalTransport>(async () =>
                Profile.Kind == ConnectionKind.Ssh
                    ? await SshTransport.OpenAsync(Profile, secret, trust, prompt, initialSize.Cols, initialSize.Rows, cancellation)
                    : new SerialTransport(Profile), cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!Recording && Profile.AutoLog.Length > 0)
            {
                try { await log.StartAsync(Profile.AutoLog); }
                catch (Exception ex) { logError = "自动录制失败 · " + ex.Message; }
            }
            outgoing = Channel.CreateBounded<byte[]>(128);
            var drain = outgoing.Reader;
            writes = Task.Run(() => WriteInputAsync(transport, drain, cancellation));
            Online = true;
            if (Profile.Kind == ConnectionKind.Ssh) TransferCredential = secret;
            terminal.SetConnected(true);
            Update(logError ?? "已连接");
            read = ReadOutputAsync(transport, cancellation);
            var finished = await Task.WhenAny(read, writes);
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

    private async Task ReadOutputAsync(ITerminalTransport transport, CancellationToken cancellation)
    {
        var encoding = Profile.GetEncoding();
        var decoder = encoding.GetDecoder();
        bool utf8 = encoding.CodePage == Encoding.UTF8.CodePage;
        var buffer = new byte[16384];
        var chars = new char[encoding.GetMaxCharCount(buffer.Length)];
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                int count;
                try
                {
                    count = transport is SerialTransport serial
                        ? await Task.Run(() => serial.Read(buffer), cancellation)
                        : await transport.Stream.ReadAsync(buffer.AsMemory(), cancellation);
                }
                catch (TimeoutException) when (transport is SerialTransport) { continue; }
                if (count == 0) break;

                string timestamp = CurrentTimestamp();
                string text = new(chars, 0, decoder.GetChars(buffer, 0, count, chars, 0));
                await outputGate.WaitAsync();
                try
                {
                    await AppendLogAsync(buffer.AsMemory(0, count), text, timestamp);
                    await terminal.WriteAsync(utf8 ? Convert.ToBase64String(buffer, 0, count) : text, utf8, timestamp, cancellation);
                }
                finally { outputGate.Release(); }
            }
        }
        finally
        {
            string remaining = new(chars, 0, decoder.GetChars([], 0, 0, chars, 0, flush: true));
            if (remaining.Length > 0)
            {
                await outputGate.WaitAsync();
                try
                {
                    string timestamp = CurrentTimestamp();
                    await AppendLogAsync(ReadOnlyMemory<byte>.Empty, remaining, timestamp);
                    if (!utf8 && !cancellation.IsCancellationRequested)
                        await terminal.WriteAsync(remaining, false, timestamp, cancellation);
                }
                finally { outputGate.Release(); }
            }
        }
    }

    private static string CurrentTimestamp() => DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private async Task AppendLogAsync(ReadOnlyMemory<byte> bytes, string text, string timestamp)
    {
        try { await log.AppendAsync(bytes, text, ShowTimestamps ? timestamp : null); }
        catch (Exception ex)
        {
            try { await log.StopAsync(); }
            catch (IOException) { }
            Update("日志写入失败 · " + ex.Message);
        }
    }

    private async Task WriteInputAsync(ITerminalTransport transport, ChannelReader<byte[]> input, CancellationToken cancellation)
    {
        (uint Cols, uint Rows) previous = (0, 0);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        var tick = timer.WaitForNextTickAsync(cancellation).AsTask();
        var available = input.WaitToReadAsync(cancellation).AsTask();
        while (true)
        {
            var finished = await Task.WhenAny(tick, available).ConfigureAwait(false);
            if (finished == available)
            {
                if (!await available.ConfigureAwait(false)) break;
                while (input.TryRead(out var bytes))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (transport is SerialTransport serial) serial.Write(bytes);
                    else await transport.Stream.WriteAsync(bytes.AsMemory(), cancellation).ConfigureAwait(false);
                }
                if (transport is SshTransport)
                    await transport.Stream.FlushAsync(cancellation).ConfigureAwait(false);
                available = input.WaitToReadAsync(cancellation).AsTask();
            }
            if (tick.IsCompleted)
            {
                if (!await tick.ConfigureAwait(false)) break;
                var current = size;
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
        if (!outgoing.Writer.TryWrite(bytes))
        {
            Update("发送队列已满，请等待后重试。");
            return;
        }
        if (!binary && Profile.Kind == ConnectionKind.Serial && Profile.LocalEcho)
            _ = EchoInputAsync(value == "\r" ? "\r\n" : value, lifetime!.Token);
    }

    private async Task EchoInputAsync(string text, CancellationToken cancellation)
    {
        await outputGate.WaitAsync();
        try
        {
            if (!Online || cancellation.IsCancellationRequested) return;
            string timestamp = CurrentTimestamp();
            await AppendLogAsync(ReadOnlyMemory<byte>.Empty, text, timestamp);
            await terminal.WriteAsync(text, false, timestamp, cancellation);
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
            string? snapshot = SessionLog.IsText(path) ? await terminal.ReadLogSnapshotAsync(ShowTimestamps) : null;
            if (Online) await log.StartAsync(path, snapshot);
        }
        finally
        {
            outputGate.Release();
            Changed?.Invoke();
        }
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
