using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MyShell.Workbench;

namespace MyShell.Modules.Terminal;

internal sealed class TerminalView(string? dataDirectory = null) : IDisposable
{
    private const string TerminalUrl = "https://terminal.myshell.local/index.html";
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? writing;
    private int writeId;
    private bool disposed;
    private bool failed;
    private TerminalBackdrop? backdrop;
    public WebView2 View { get; } = new() { DefaultBackgroundColor = System.Drawing.Color.Black };
    public uint Columns { get; private set; } = 80;
    public uint Rows { get; private set; } = 24;
    public bool IsReady => !disposed && !failed && ready.Task.IsCompletedSuccessfully;
    public bool Failed => failed;
    public event Action<string>? RendererFailed;
    public event Action<string, bool>? Input;
    public event Action? Resized;
    public event Action? Focused;
    public event Action? ReconnectRequested;
    public event Action<HighlightRule[]>? HighlightRulesChanged;

    public async Task InitializeAsync()
    {
        var bundledRuntime = await BundledWebViewRuntime.FindAsync();
        if (disposed) return;
        string settingsRoot = dataDirectory ?? ProfileStore.Default.DirectoryPath;
        var environment = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: bundledRuntime,
            userDataFolder: Path.Combine(settingsRoot, bundledRuntime is not null ? "WebView2Portable" : "WebView2"));
        if (disposed) return;
        await View.EnsureCoreWebView2Async(environment);
        if (disposed) return;
        var core = View.CoreWebView2;
        core.SetVirtualHostNameToFolderMapping("terminal.myshell.local",
            Path.Combine(AppContext.BaseDirectory, "Terminal"), CoreWebView2HostResourceAccessKind.Deny);
        string backgroundDirectory = Directory.CreateDirectory(Path.Combine(settingsRoot, "Backgrounds")).FullName;
        core.SetVirtualHostNameToFolderMapping("background.myshell.local", backgroundDirectory,
            CoreWebView2HostResourceAccessKind.DenyCors);
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsStatusBarEnabled = false;
        core.NavigationStarting += (_, args) => args.Cancel = args.Uri != TerminalUrl;
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.WebMessageReceived += OnMessage;
        core.NavigationCompleted += (_, args) =>
        {
            if (!args.IsSuccess && !ready.Task.IsCompleted)
                Fail("无法打开终端页面，请重新打开标签。");
        };
        core.ProcessFailed += (_, args) =>
        {
            if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or
                CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                Fail("终端渲染进程无法继续工作，请重新打开标签。");
        };
        core.Navigate(TerminalUrl);
        try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException)
        {
            Fail("终端页面初始化超时，请重新打开标签。");
            await ready.Task;
        }
    }

    private void Fail(string message)
    {
        if (disposed || failed) return;
        failed = true;
        var error = new IOException(message);
        ready.TrySetException(error);
        writing?.TrySetException(error);
        RendererFailed?.Invoke(message);
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source != TerminalUrl || disposed || failed) return;
        using var json = JsonDocument.Parse(args.WebMessageAsJson);
        var message = json.RootElement;
        string? type = message.GetProperty("type").GetString();
        switch (type)
        {
            case "ready":
            case "resize":
                Columns = Math.Clamp(message.GetProperty("cols").GetUInt32(), 2, 1000);
                Rows = Math.Clamp(message.GetProperty("rows").GetUInt32(), 1, 1000);
                if (type == "ready" && ready.TrySetResult())
                    SendBackdrop();
                Resized?.Invoke();
                break;
            case "input":
            case "binary":
                Input?.Invoke(message.GetProperty("data").GetString() ?? "", type == "binary");
                break;
            case "written":
                if (message.GetProperty("id").GetInt32() == writeId) writing?.TrySetResult();
                break;
            case "copy":
                if (message.GetProperty("data").GetString() is { Length: > 0 } text)
                    try { Clipboard.SetText(text); } catch (System.Runtime.InteropServices.ExternalException) { }
                break;
            case "focused":
                Focused?.Invoke();
                break;
            case "reconnect":
                ReconnectRequested?.Invoke();
                break;
            case "highlight-rules":
                if (message.GetProperty("rules").Deserialize<HighlightRule[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    is { } rules)
                    HighlightRulesChanged?.Invoke(rules);
                break;
            case "paste":
                try
                {
                    if (Clipboard.ContainsText()) Send(new { type = "paste", data = Clipboard.GetText() });
                }
                catch (System.Runtime.InteropServices.ExternalException) { }
                break;
        }
    }

    private void Send<T>(T value)
    {
        if (IsReady)
            View.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(value));
    }

    public void Activate()
    {
        if (!View.IsVisible) return;
        View.Focus();
        Send(new { type = "focus" });
    }
    public void ShowSearch()
    {
        View.Focus();
        Send(new { type = "search" });
    }
    public void EditHighlightRules()
    {
        View.Focus();
        Send(new { type = "edit-highlights" });
    }
    public void SetHighlightRules(HighlightRule[] rules) => Send(new
    {
        type = "highlights",
        rules = rules.Select(rule => new { pattern = rule.Pattern, regex = rule.Regex, caseSensitive = rule.CaseSensitive, color = rule.Color, background = rule.Background })
    });
    public void SetConnected(bool connected) => Send(new { type = "connection", connected });
    public void SetShowTimestamps(bool enabled) => Send(new { type = "timestamps", enabled });
    public void SetBackdrop(TerminalBackdrop? value)
    {
        if (value == backdrop) return;
        bool changedImage = backdrop?.Url != value?.Url;
        backdrop = value;
        SendBackdrop(changedImage);
    }

    private void SendBackdrop(bool changedImage = true)
    {
        var message = new Dictionary<string, object?>
        {
            ["type"] = "backdrop", ["opacity"] = backdrop?.Opacity,
            ["width"] = backdrop?.Width, ["height"] = backdrop?.Height,
            ["x"] = backdrop?.X, ["y"] = backdrop?.Y
        };
        if (changedImage) message["url"] = backdrop?.Url;
        Send(message);
    }

    public void ApplySettings(Profile profile)
    {
        Send(new
        {
            type = "settings",
            convertEol = profile.Kind == ConnectionKind.Serial && profile.ConvertEol,
            scrollback = Math.Clamp(profile.ScrollbackLines, Profile.DefaultScrollback, 100_000)
        });
        SetHighlightRules(profile.HighlightRules ?? []);
    }
    public async Task<string> ReadLogSnapshotAsync(bool includeTimestamps)
    {
        if (!IsReady) throw new IOException("终端历史尚未就绪。");
        var result = await View.ExecuteScriptAsync(includeTimestamps ? "readLogSnapshot(true)" : "readLogSnapshot()")
            .WaitAsync(TimeSpan.FromSeconds(15));
        return JsonSerializer.Deserialize<string>(result) ?? throw new IOException("无法读取终端历史。");
    }

    public async Task WriteAsync(IReadOnlyList<TerminalChunk> chunks)
    {
        if (!IsReady) throw new IOException("终端页面未就绪。");
        writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Send(new { type = "output", chunks, id = ++writeId });
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException)
        {
            Fail("终端页面写入超时，请重新打开标签。");
            await writing.Task;
        }
        catch (InvalidOperationException)
        {
            Fail("终端页面无法接收输出，请重新打开标签。");
            await writing.Task;
        }
        finally { writing = null; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ready.TrySetCanceled();
        writing?.TrySetCanceled();
        View.Dispose();
    }
}

internal sealed record TerminalChunk(string Text, string Timestamp);
