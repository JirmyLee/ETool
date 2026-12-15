using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyShell;
using MyShell.Modules.Network;
using MyShell.Modules.Terminal;
using MyShell.Modules.Transfer;
using MyShell.Workbench;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"ETool-Tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            int exitCode = 0;
            try
            {
                await WorkspaceAndSettingsAsync(directory);
                await TerminalLogAsync(directory);
                await NetworkLogAsync(directory);
                await NetworkLogContextMenuAsync();
                await NetworkLoopbackAsync();
                await TransferPageAsync();
                await UploadStagingAsync();
                if (args.Contains("--webview")) await WebViewAsync(directory);
                if (Environment.GetEnvironmentVariable("ETOOL_TEST_FTP_PORT") is { } port)
                    await FtpAsync(directory, int.Parse(port));
                if (Environment.GetEnvironmentVariable("ETOOL_TEST_SSH_PORT") is { } sshPort &&
                    Environment.GetEnvironmentVariable("ETOOL_TEST_SSH_FINGERPRINT") is { } fingerprint)
                    await SshAsync(directory, int.Parse(sshPort), fingerprint);
                Console.WriteLine("PASS");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                exitCode = 1;
            }
            finally { app.Shutdown(exitCode); }
        };
        try { return app.Run(); }
        finally
        {
            // WebView2 releases the profile lock after its isolated browser exits.
            for (int attempt = 1; ; attempt++)
            {
                try { Directory.Delete(directory, recursive: true); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 20)
                    {
                        Console.Error.WriteLine($"Could not clean up '{directory}': {ex.Message}");
                        break;
                    }
                    Thread.Sleep(100);
                }
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    private static async Task WorkspaceAndSettingsAsync(string root)
    {
        string directory = Path.Combine(root, "config");
        var store = new ProfileStore(directory);
        Profile[] profiles = [new Profile { Name = "Existing", Host = "localhost", Username = "tester" }];
        store.Write("sessions.json", profiles);
        File.WriteAllText(Path.Combine(directory, "host-keys.json"), "{");
        var window = new MainWindow(store);
        Check(window.Profiles.Items.Count == 1, "Host-key corruption blocked the session list.");
        Check(window.Status.Text.Contains("host-keys.json", StringComparison.Ordinal), "Host-key error was hidden.");
        var workspace = Field<Workspace>(window, "workspace");
        var first = new NetworkPage();
        workspace.Add(first);
        await workspace.CloseAsync(first);
        var next = new NetworkPage();
        workspace.Add(next);
        Check(window.Tabs.Items.Count == 1 && window.TabsTwo.Items.Count == 0 && workspace.Current == next,
            "Reopened page must be in the visible pane.");
        workspace.ShowInOtherPane(next);
        workspace.SetLayout(SplitLayout.Stacked);
        workspace.SetLayout(SplitLayout.Single);
        Check(window.Tabs.Items.Count == 1 && workspace.Current == next, "Merging panes lost the active page.");
        await workspace.CloseAsync(next);
        window.Close();

        store.Read("sessions.json", Array.Empty<Profile>(), out var stale);
        var settings = new SessionSettings(store);
        var additions = profiles.Append(profiles[0] with { Id = Guid.NewGuid(), Name = "New" }).ToArray();
        string current = settings.SaveProfiles(additions, stale);
        settings.SaveProfiles(additions, current);
        try
        {
            store.Replace("sessions.json", Array.Empty<Profile>(), stale);
            throw new InvalidOperationException("A stale revision overwrote the session file.");
        }
        catch (ConfigChangedException) { }
        Check(store.Read("sessions.json", Array.Empty<Profile>()).Length == 2, "A concurrent update was lost.");

        string sessionFile = Path.Combine(directory, "sessions.json");
        File.WriteAllText(sessionFile, "[null]");
        var invalid = new MainWindow(store);
        Check(invalid.Profiles.Items.Count == 0 && File.ReadAllText(sessionFile) == "[null]",
            "Invalid records should be reported and preserved.");
        invalid.Close();
        var (backup, brokenRevision) = settings.InspectBackup();
        Check(backup.Length == 2, "Previous session data was not backed up.");
        settings.RestoreProfiles(backup, brokenRevision);
        Check(settings.ReadProfiles(out _).Length == 2 &&
            File.ReadAllText(Directory.GetFiles(directory, "sessions.before-restore-*.bak").Single()) == "[null]",
            "Recovery did not retain the damaged configuration for inspection.");
        Console.WriteLine("Workspace, settings conflict and backup recovery passed.");
    }

    private static async Task TerminalLogAsync(string root)
    {
        string path = Path.Combine(root, "terminal.txt");
        File.WriteAllText(path, "previous");
        var log = new SessionLog();
        await log.StartAsync(path, "history\r\n");
        await log.AppendBatchAsync(
        [
            new([], "\u001b[31", "01:02:03.001"),
            new([], "mred\u001b[0m\r", "01:02:03.002"),
            new([], "\n\u001b]0;window", "01:02:03.003"),
            new([], " title\u001b\\plain\rprogress", "01:02:03.004")
        ], timestamps: true);
        await log.TogglePauseAsync();
        await log.AppendBatchAsync([new([], "\u001b[3", "")], timestamps: false);
        await log.TogglePauseAsync();
        await log.AppendBatchAsync([new([], "1mresume\u001b[0m", "")], timestamps: false);
        await log.StopAsync();
        await log.StartAsync(path);
        await log.AppendBatchAsync([new([], "next", "01:02:03.005")], timestamps: true);
        await log.StopAsync();
        string[] expected =
        [
            "previous", "history", "[01:02:03.002] red", "[01:02:03.004] plain",
            "[01:02:03.004] progress", "resume", "[01:02:03.005] next"
        ];
        Check(File.ReadAllLines(path).SequenceEqual(expected), "Transcript boundaries or split control sequences were wrong.");

        string raw = Path.Combine(root, "terminal.bin");
        byte[] bytes = [0, 27, 255, 10];
        await log.StartAsync(raw);
        await log.AppendBatchAsync([new(bytes, "Ignored", "00:00:00.000")], timestamps: true);
        await log.StopAsync();
        Check(File.ReadAllBytes(raw).SequenceEqual(bytes), "Binary log changed the device bytes.");
        Console.WriteLine("Terminal transcript and binary logs passed.");
    }

    private static async Task NetworkLogAsync(string root)
    {
        var now = DateTimeOffset.Now;
        var rows = new NetworkLogRows();
        var display = new NetworkLogDisplay(rows, 10);
        display.Reset(NetworkFormat.Utf8, false);
        foreach (byte value in Encoding.UTF8.GetBytes("\u6d4b\U0001F600\r\nnext"))
            display.Append(new NetworkLogPacket(now, false, "a", [value], 1));
        Check(rows.SequenceEqual(new[] { "RX \u2190 a  \u6d4b\U0001F600", "RX \u2190 a  next" }), "Split UTF-8 changed.");
        for (int i = 0; i < 15; i++)
            display.Append(new NetworkLogPacket(now, false, "b", Encoding.UTF8.GetBytes($"row{i}\n"), 2));
        display.Append(new NetworkLogPacket(now, false, "a", "tail"u8.ToArray(), 1));
        Check(rows.Count <= 10 && rows[^1].EndsWith("tail"), "Row eviction corrupted active stream positions.");

        var history = new NetworkLogHistory(4, 4);
        byte[] split = Encoding.UTF8.GetBytes("\U0001F600");
        history.Append(new NetworkLogPacket(now, false, "a", split[..3], 1));
        history.Append(new NetworkLogPacket(now, false, "a", [split[3], 13, 10], 1));
        history.EndStream(1);
        display.Reset(NetworkFormat.Utf8, false);
        history.Replay(display);
        Check(rows.Single().EndsWith("\U0001F600"), "Reformatting at the byte limit lost a split character.");

        string output = Directory.CreateDirectory(Path.Combine(root, "peers")).FullName;
        var capture = new ReceiveLog(output, ReceiveLogRotation.Hourly, NetworkFormat.Utf8);
        Check(capture.AppendBlock(now, "127.0.0.1:111", "A1"u8.ToArray(), 1, peer: true), "Capture queue rejected A.");
        Check(capture.AppendBlock(now, "127.0.0.1:222", "B\n"u8.ToArray(), 2, peer: true), "Capture queue rejected B.");
        Check(capture.AppendBlock(now, "127.0.0.1:111", "A2\r"u8.ToArray(), 1, peer: true), "Capture queue rejected A tail.");
        Check(capture.AppendBlock(now, "127.0.0.1:111", "\n"u8.ToArray(), 1, peer: true), "Capture queue rejected CRLF.");
        Check(capture.EndStream(1) && capture.EndStream(2), "Capture queue lost an end marker.");
        await capture.StopAsync();
        string[] files = Directory.GetFiles(output);
        Check(files.Length == 2 &&
            File.ReadAllText(files.Single(file => file.Contains("_peer-1-"))) == "A1A2\r\n" &&
            File.ReadAllText(files.Single(file => file.Contains("_peer-2-"))) == "B\n",
            "Text capture mixed peers or changed original newlines.");

        var page = new NetworkPage();
        var append = typeof(NetworkPage).GetMethod("LogPacket", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var block = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("123456789abcdef\n", 512)));
        var elapsed = new List<double>();
        for (int i = 1; i <= 157; i++)
        {
            var timer = Stopwatch.StartNew();
            append.Invoke(page, [false, "loopback", block, 1L, false]);
            if (i is 129 or 143 or 157) elapsed.Add(timer.Elapsed.TotalMilliseconds);
        }
        Check(page.Log.Items.Count <= 20_000, "Network display exceeded its row limit.");
        await page.DisposeAsync();
        Console.WriteLine($"Network log passed. Packet 129/143/157, ms: {string.Join(", ", elapsed.Select(x => x.ToString("F2")))}");
    }

    private static async Task NetworkLogContextMenuAsync()
    {
        var page = new NetworkPage();
        var window = ShowTestWindow(page);
        try
        {
            var menu = page.Log.ContextMenu ?? throw new InvalidOperationException("The log has no context menu.");
            var copy = (MenuItem)menu.Items[0];
            Check(copy.Command == ApplicationCommands.Copy, "The context menu must use the log copy command.");
            Check(!ApplicationCommands.Copy.CanExecute(null, page.Log), "An empty log must disable copy.");

            var rows = Field<NetworkLogRows>(page, "lines");
            rows.Add("RX first");
            rows.Add("TX second");
            page.Log.SelectedIndex = 0;
            window.UpdateLayout();

            var row = (ListBoxItem)page.Log.ItemContainerGenerator.ContainerFromIndex(1);
            var source = System.Windows.Media.VisualTreeHelper.GetChild(row, 0);
            page.Log.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
            {
                RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent,
                Source = source
            });

            menu.PlacementTarget = page.Log;
            menu.IsOpen = true;
            Check(menu.IsOpen && copy.CommandTarget == page.Log &&
                ApplicationCommands.Copy.CanExecute(null, copy.CommandTarget) && (string)page.Log.SelectedItem == "TX second",
                "Right-click must select the clicked row and route the enabled copy command to the log.");
            menu.IsOpen = false;
            Console.WriteLine("Network log context menu and row selection passed.");
        }
        finally
        {
            window.Close();
            await page.DisposeAsync();
        }
    }

    private static async Task NetworkLoopbackAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        await using var server = new NetworkConnection(NetworkMode.TcpServer);
        await using var client = new NetworkConnection(NetworkMode.TcpClient);
        var peer = new TaskCompletionSource<NetworkPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.PeerChanged += (value, added) => { if (added) peer.TrySetResult(value); };
        server.Received += (_, bytes) => received.TrySetResult(bytes);
        client.Received += (_, bytes) => reply.TrySetResult(bytes);
        await server.StartAsync(IPAddress.Loopback, 0, "", 0, null);
        server.BeginReceiving();
        await client.StartAsync(IPAddress.Loopback, 0, "127.0.0.1", server.LocalEndPoint!.Port, null);
        client.BeginReceiving();
        await client.SendAsync([1], null, "", 0, token);
        await server.SendAsync([2], await peer.Task.WaitAsync(token), "", 0, token);
        Check((await received.Task.WaitAsync(token))[0] == 1 && (await reply.Task.WaitAsync(token))[0] == 2, "TCP payloads changed.");

        await using var udp = new NetworkConnection(NetworkMode.Udp);
        await udp.StartAsync(IPAddress.Loopback, 0, "", 0, null);
        var datagram = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        udp.Received += (_, bytes) => datagram.TrySetResult(bytes);
        udp.BeginReceiving();
        await udp.SendAsync([3], null, "127.0.0.1", udp.LocalEndPoint!.Port, token);
        Check((await datagram.Task.WaitAsync(token))[0] == 3, "UDP payload changed.");
        Console.WriteLine("TCP and UDP loopback passed.");
    }

    private static async Task TransferPageAsync()
    {
        var connection = new RemoteDirectory();
        var page = new TransferPage("Local test", "loopback", _ => Task.FromResult<IRemoteFiles>(connection));
        page.Start();
        await Field<Task>(page, "running");
        var path = Field<TextBox>(page, "remotePath");
        var mkdir = Field<Button>(page, "mkdir");
        var navigate = typeof(TransferPage).GetMethod("BrowseRemote", BindingFlags.NonPublic | BindingFlags.Instance)!;
        path.Text = "/missing";
        Check(!mkdir.IsEnabled, "An unconfirmed path allowed remote writes.");
        navigate.Invoke(page, [path.Text]);
        await Field<Task>(page, "running");
        Check(path.Text == "/ok" && mkdir.IsEnabled, "A failed list operation left a stale visible path.");
        connection.IsConnected = false;
        navigate.Invoke(page, ["/missing"]);
        await Field<Task>(page, "running");
        Check(!page.Connected && Field<Button>(page, "connect").IsEnabled && path.Text.Length == 0,
            "A lost connection did not restore the connection entry point.");
        await page.DisposeAsync();
        Console.WriteLine("Transfer navigation and reconnect passed.");
    }

    private static async Task UploadStagingAsync()
    {
        string? staged = null;
        bool removed = false;
        try
        {
            await RemoteUpload.StageAsync("/safe/final", (path, _) =>
            {
                removed = path == staged;
                return Task.CompletedTask;
            }, path =>
            {
                staged = path;
                throw new OperationCanceledException();
            });
            throw new InvalidOperationException("Cancellation was not propagated.");
        }
        catch (OperationCanceledException) { }
        Check(removed && staged is not null && staged.StartsWith("/safe/.etool-") && staged.EndsWith(".part"),
            "Failed upload did not clean up its own temporary destination.");
        Console.WriteLine("Upload cleanup passed.");
    }

    private static async Task WebViewAsync(string root)
    {
        using var view = new TerminalView(root);
        var window = ShowTestWindow(view.View);
        try
        {
            await view.InitializeAsync();
            view.ApplySettings(new Profile());
            await view.WriteAsync([new("ordinary\r\n", "01:01:01.001"), new("\u001b[?1049happ", "01:01:01.002")]);
            string snapshot = await view.ReadLogSnapshotAsync(true);
            Check(snapshot.Contains("[01:01:01.001] ordinary") && !snapshot.Contains("app"), "The alternate buffer replaced saved history.");
            await view.WriteAsync([new("\u001b[?1049l", "01:01:01.003")]);
            var block = string.Concat(Enumerable.Repeat("123456789abcdef\r\n", 900));
            var elapsed = new List<double>();
            for (int i = 1; i <= 26; i++)
            {
                var timer = Stopwatch.StartNew();
                await view.WriteAsync([new(block, $"00:00:00.{i:000}")]);
                if (i >= 23) elapsed.Add(timer.Elapsed.TotalMilliseconds);
            }
            snapshot = await view.ReadLogSnapshotAsync(true);
            Check(!snapshot.Contains("ordinary") && snapshot.Contains("[00:00:00.026] 123456789abcdef"),
                "Timestamps were misplaced after scrollback eviction.");
            int before = snapshot.Split("\r\n").Count(line => line.StartsWith("["));
            await view.View.ExecuteScriptAsync("term.resize(11, 24);");
            snapshot = await view.ReadLogSnapshotAsync(true);
            int after = snapshot.Split("\r\n").Count(line => line.StartsWith("["));
            Check(after > 0 && after <= before && snapshot.Contains("[00:00:00.026] 123456789abcdef"),
                "Reflow lost timestamp alignment.");
            Console.WriteLine($"WebView passed. Post-trim batches, ms: {string.Join(", ", elapsed.Select(x => x.ToString("F2")))}");
        }
        finally { await CloseWebViewAsync(view, window, () => { view.Dispose(); return Task.CompletedTask; }); }
    }

    private static async Task FtpAsync(string root, int port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var profile = new Profile { Host = "127.0.0.1", Username = "tester", Port = port };
        using var ftp = await FtpFiles.ConnectAsync(profile, "temporary", false, timeout.Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        byte[] bytes = new byte[2 * 1024 * 1024];
        new Random(43).NextBytes(bytes);
        string source = Path.Combine(root, "upload.bin");
        string fetched = Path.Combine(root, "download.bin");
        File.WriteAllBytes(source, bytes);
        try
        {
            await ftp.UploadAsync(source, "/final.bin", new CallbackProgress(value => { if (value > 0) cancel.Cancel(); }), cancel.Token);
            throw new InvalidOperationException("FTP upload unexpectedly reached commit.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check((await ftp.ListAsync("/", timeout.Token)).Count == 0, "Canceled FTP upload left a file.");
        var progress = new CallbackProgress(_ => { });
        await ftp.UploadAsync(source, "/final.bin", progress, timeout.Token);
        var entry = (await ftp.ListAsync("/", timeout.Token)).Single();
        await ftp.DownloadAsync(entry, fetched, progress, timeout.Token);
        Check(File.ReadAllBytes(fetched).SequenceEqual(bytes), "FTP round trip changed the payload.");
        Console.WriteLine("FTP canceled, cleaned up, retried and verified.");
    }

    private static Window ShowTestWindow(FrameworkElement content)
    {
        var window = new Window
        {
            Content = content, Width = 750, Height = 400, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -16000, Top = -16000
        };
        window.Show();
        return window;
    }

    private static async Task SshAsync(string root, int port, string fingerprint)
    {
        string binary = Path.Combine(root, "ssh.bin");
        var profile = new Profile { Host = "127.0.0.1", Username = "tester", Port = port, AutoLog = binary };
        bool Trust(string _, string received) => received == fingerprint;
        var session = new TerminalSession(profile, Trust, _ => null, root);
        var window = ShowTestWindow(session.View);
        try
        {
            session.Connect("temporary");
            var run = Field<Task>(session, "running");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            while (session.InUse && !session.Online) await Task.Delay(20, timeout.Token);
            Check(session.Online, $"SSH did not connect: {session.Status}");
            await run.WaitAsync(timeout.Token);
            var actual = File.ReadAllBytes(binary);
            Check(actual.Length == 512 * 1024 && actual.All(value => value == (byte)'x'),
                $"SSH output was truncated or changed: {actual.Length} bytes.");
            Console.WriteLine("SSH terminal drained all 512 KiB into the binary log.");
        }
        finally
        {
            await CloseWebViewAsync(Field<TerminalView>(session, "terminal"), window, () => session.DisposeAsync().AsTask());
        }

        using var sftp = new SftpFiles(await SshConnection.ConnectAsync(profile, "temporary", Trust, _ => null,
            info => new Renci.SshNet.SftpClient(info), CancellationToken.None));
        using var cancel = new CancellationTokenSource();
        try
        {
            await sftp.UploadAsync(binary, "/final.bin", new CallbackProgress(value => { if (value > 0) cancel.Cancel(); }), cancel.Token);
            throw new InvalidOperationException("SFTP upload unexpectedly reached commit.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check((await sftp.ListAsync("/", CancellationToken.None)).Count == 0, "Canceled SFTP upload left a file.");
        var progress = new CallbackProgress(_ => { });
        await sftp.UploadAsync(binary, "/final.bin", progress, CancellationToken.None);
        var entry = (await sftp.ListAsync("/", CancellationToken.None)).Single();
        string output = Path.Combine(root, "sftp-download.bin");
        await sftp.DownloadAsync(entry, output, progress, CancellationToken.None);
        Check(File.ReadAllBytes(output).SequenceEqual(File.ReadAllBytes(binary)), "SFTP round trip changed the payload.");
        Console.WriteLine("SFTP canceled, cleaned up, retried and verified.");
    }

    private static async Task CloseWebViewAsync(TerminalView view, Window window, Func<Task> dispose)
    {
        var environment = view.View.CoreWebView2?.Environment;
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (environment is not null) environment.BrowserProcessExited += OnBrowserExit;
        try
        {
            await dispose();
            window.Close();
            if (environment is not null)
            {
                try { await exited.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
                catch (TimeoutException) { }
            }
        }
        finally { if (environment is not null) environment.BrowserProcessExited -= OnBrowserExit; }

        void OnBrowserExit(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2BrowserProcessExitedEventArgs args) =>
            exited.TrySetResult();
    }

    private sealed class CallbackProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class RemoteDirectory : IRemoteFiles
    {
        public bool IsConnected { get; set; } = true;
        public Task<string> ChangeDirectoryAsync(string? path, CancellationToken token) => Task.FromResult(path ?? "/ok");
        public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken token) =>
            path == "/ok" ? Task.FromResult<IReadOnlyList<RemoteEntry>>([]) : throw new IOException("No listing");
        public Task DownloadAsync(RemoteEntry entry, string local, IProgress<double> progress, CancellationToken token) => throw new NotSupportedException();
        public Task UploadAsync(string local, string remote, IProgress<double> progress, CancellationToken token) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path, CancellationToken token) => throw new NotSupportedException();
        public Task RenameAsync(RemoteEntry entry, string path, CancellationToken token) => throw new NotSupportedException();
        public Task DeleteFileAsync(string path, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() => IsConnected = false;
    }
}
