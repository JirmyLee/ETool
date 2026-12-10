using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MyShell.Workbench;

namespace MyShell.Modules.Terminal;

internal sealed class TerminalView : IDisposable
{
    private const string TerminalUrl = "https://terminal.myshell.local/index.html";
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? writing;
    private int writeId;
    private bool disposed;
    private TerminalBackdrop? backdrop;
    public WebView2 View { get; } = new() { DefaultBackgroundColor = System.Drawing.Color.Black };
    public uint Columns { get; private set; } = 80;
    public uint Rows { get; private set; } = 24;
    public bool IsReady => !disposed && ready.Task.IsCompletedSuccessfully;
    public event Action<string, bool>? Input;
    public event Action? Resized;
    public event Action? Focused;
    public event Action? ReconnectRequested;
    public event Action<HighlightRule[]>? HighlightRulesChanged;

    public async Task InitializeAsync()
    {
        var bundledRuntime = await BundledWebViewRuntime.FindAsync();
        if (disposed) return;
        var environment = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: bundledRuntime,
            userDataFolder: Path.Combine(ProfileStore.DataDirectory, bundledRuntime is not null ? "WebView2Portable" : "WebView2"));
        if (disposed) return;
        await View.EnsureCoreWebView2Async(environment);
        if (disposed) return;
        var core = View.CoreWebView2;
        core.SetVirtualHostNameToFolderMapping("terminal.myshell.local",
            Path.Combine(AppContext.BaseDirectory, "Terminal"), CoreWebView2HostResourceAccessKind.Deny);
        Directory.CreateDirectory(BackgroundSettings.DirectoryPath);
        core.SetVirtualHostNameToFolderMapping("background.myshell.local", BackgroundSettings.DirectoryPath,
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
        core.ProcessFailed += (_, _) =>
        {
            var error = new IOException("终端渲染进程已停止，请重新打开标签。");
            ready.TrySetException(error);
            writing?.TrySetException(error);
        };
        core.Navigate(TerminalUrl);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source != TerminalUrl || disposed) return;
        using var json = JsonDocument.Parse(args.WebMessageAsJson);
        var message = json.RootElement;
        switch (message.GetProperty("type").GetString())
        {
            case "ready":
            case "resize":
                Columns = Math.Clamp(message.GetProperty("cols").GetUInt32(), 2, 1000);
                Rows = Math.Clamp(message.GetProperty("rows").GetUInt32(), 1, 1000);
                if (message.GetProperty("type").GetString() == "ready" && ready.TrySetResult())
                    SendBackdrop();
                Resized?.Invoke();
                break;
            case "input":
            case "binary":
                Input?.Invoke(message.GetProperty("data").GetString() ?? "", message.GetProperty("type").GetString() == "binary");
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
        if (!disposed && ready.Task.IsCompletedSuccessfully)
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
    public void ClearScreen()
    {
        View.Focus();
        Send(new { type = "clear" });
    }
    public void SetConnected(bool connected) => Send(new { type = "connection", connected });
    public void SetShowTimestamps(bool enabled) => Send(new { type = "timestamps", enabled });
    public void SetBackdrop(TerminalBackdrop? value)
    {
        if (value == backdrop) return;
        backdrop = value;
        SendBackdrop();
    }

    private void SendBackdrop() => Send(new
    {
        type = "backdrop",
        url = backdrop?.Url,
        opacity = backdrop?.Opacity,
        width = backdrop?.Width,
        height = backdrop?.Height,
        x = backdrop?.X,
        y = backdrop?.Y
    });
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

    public async Task WriteAsync(string data, bool binary, string timestamp, CancellationToken cancellation)
    {
        if (data.Length == 0 || disposed) return;
        writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Send(new { type = "output", data, binary, timestamp, id = ++writeId });
        try { await writing.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellation); }
        finally { writing = null; }
    }

    public void Dispose()
    {
        disposed = true;
        ready.TrySetCanceled();
        writing?.TrySetCanceled();
        View.Dispose();
    }
}
