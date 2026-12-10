using System.Collections.ObjectModel;
using System.IO;
using System.IO.Ports;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using MyShell.Modules.Terminal;
using MyShell.Workbench;

namespace MyShell.Modules.Network;

internal partial class NetworkPage : UserControl, IWorkspacePage
{
    private const int MaxLogEntries = 20000;
    private const int MaxLogBytes = 1024 * 1024;
    private readonly DispatcherTimer autoTimer = new();
    private readonly ObservableCollection<NetworkPeer> peers = new();
    private readonly ObservableCollection<string> lines = new();
    private readonly Queue<NetworkLogPacket> packets = new();
    private readonly NetworkLogDisplay display;
    private readonly Dictionary<string, long> peerStreams = new();
    private NetworkConnection? connection;
    private Task? connectionWork, stopWork;
    private Task? sendWork;
    private CancellationTokenSource? sendLifetime;
    private ReceiveLog? receiveLog;
    private Task? receiveLogWork;
    private bool receiveLogStopping, receiveLogOverloaded;
    private bool ready, disposed;
    private long tx, rx, nextStream, connectionStream;
    private int loggedBytes;

    public NetworkPage()
    {
        display = new NetworkLogDisplay(lines, MaxLogEntries);
        InitializeComponent();
        Log.ItemsSource = lines;
        PeerSelector.ItemsSource = peers;
        SerialBaud.ItemsSource = Profile.BaudRatePresets;
        SerialBaud.SelectedItem = 115200;
        SerialDataBits.ItemsSource = new[] { 5, 6, 7, 8 };
        SerialDataBits.SelectedItem = 8;
        SerialStopBits.ItemsSource = new[] { "1", "1.5", "2" };
        SerialStopBits.SelectedIndex = 0;
        SerialParity.ItemsSource = Enum.GetValues<Parity>();
        SerialParity.SelectedItem = Parity.None;
        SerialFlow.ItemsSource = Enum.GetValues<Handshake>();
        SerialFlow.SelectedItem = Handshake.None;
        RefreshPorts(this, new RoutedEventArgs());
        Protocol.SelectedIndex = (int)NetworkMode.Serial;
        autoTimer.Tick += (_, _) => TrySend();
        PreviewGotKeyboardFocus += (_, _) => Focused?.Invoke();
        PreviewMouseDown += (_, _) => Focused?.Invoke();
        UpdateDisplay(this, new RoutedEventArgs());
        UpdateMode(this, null);
        UpdateCounts();
        SetStatus("未连接");
    }

    public string Title => "串口/网络调试助手";
    public FrameworkElement View => this;
    public event Action? Changed;
    public event Action? Focused;
    public bool Connected => ready;
    private NetworkMode Mode => (NetworkMode)Protocol.SelectedIndex;
    public void Activate() => (ready ? SendInput : (Control)Protocol).Focus();

    private void UpdateMode(object sender, SelectionChangedEventArgs? args)
    {
        if (ConnectionButton is null) return;
        SerialFields.Visibility = Mode == NetworkMode.Serial ? Visibility.Visible : Visibility.Collapsed;
        LocalFields.Visibility = Mode is NetworkMode.TcpServer or NetworkMode.Udp ? Visibility.Visible : Visibility.Collapsed;
        TargetFields.Visibility = Mode is NetworkMode.TcpClient or NetworkMode.Udp ? Visibility.Visible : Visibility.Collapsed;
        PeerFields.Visibility = Mode == NetworkMode.TcpServer ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
    }

    private void RefreshPorts(object? sender, EventArgs args)
    {
        string selected = SerialDevice.Text;
        try
        {
            var ports = SerialPort.GetPortNames()
                .OrderBy(port => port.Length > 3 && int.TryParse(port.AsSpan(3), out int number) ? number : int.MaxValue)
                .ToArray();
            if (SerialDevice.ItemsSource is IEnumerable<string> current && current.SequenceEqual(ports)) return;
            SerialDevice.ItemsSource = ports;
            SerialDevice.Text = string.IsNullOrEmpty(selected) && ports.Length == 1 ? ports[0] : selected;
        }
        catch (Exception ex) { SetStatus($"无法刷新串口 · {ex.Message}"); }
    }

    private void SelectSerialFlow(object sender, SelectionChangedEventArgs args)
    {
        if (SerialRts is not null)
            SerialRts.IsEnabled = SerialFlow.SelectedItem is not (Handshake.RequestToSend or Handshake.RequestToSendXOnXOff);
    }

    private void UpdateControls()
    {
        bool idle = connection is null;
        Protocol.IsEnabled = LocalFields.IsEnabled = idle;
        SerialFields.IsEnabled = idle;
        TargetFields.IsEnabled = idle || Mode == NetworkMode.Udp;
        ConnectionButton.Content = idle ? Mode switch
        {
            NetworkMode.TcpServer => "监听", NetworkMode.Udp => "打开", NetworkMode.Serial => "打开串口", _ => "连接"
        } : ready ? Mode switch
        {
            NetworkMode.TcpServer => "停止监听", NetworkMode.Serial => "关闭串口", _ => "断开"
        } : "取消";
        bool canSend = ready && (Mode != NetworkMode.TcpServer || PeerSelector.SelectedItem is NetworkPeer);
        SendButton.IsEnabled = canSend;
        AutoButton.IsEnabled = canSend || autoTimer.IsEnabled;
    }

    private void ToggleConnection(object sender, RoutedEventArgs args)
    {
        if (connection is { } open) _ = StopAsync(open, "已关闭");
        else if (!disposed) connectionWork = ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        IPAddress local = IPAddress.Loopback;
        int localPort = 0, remotePort = 0;
        string host = TargetHost.Text.Trim();
        var mode = Mode;
        if (mode is NetworkMode.TcpServer or NetworkMode.Udp &&
            (!IPAddress.TryParse(LocalAddress.Text.Trim(), out local!) || !TryPort(LocalPort.Text, true, out localPort)))
        {
            SetStatus("请输入有效的本地 IP 和端口（0–65535）。");
            return;
        }
        if (mode == NetworkMode.TcpClient && (host.Length == 0 || !TryPort(TargetPort.Text, false, out remotePort)))
        {
            SetStatus("请输入目标主机和端口（1–65535）。");
            return;
        }
        Profile? serialProfile = null;
        if (mode == NetworkMode.Serial)
        {
            string port = SerialDevice.Text.Trim().ToUpperInvariant();
            if (!port.StartsWith("COM", StringComparison.Ordinal) ||
                !int.TryParse(port.AsSpan(3), System.Globalization.NumberStyles.None, null, out int number) || number < 1 ||
                !int.TryParse(SerialBaud.Text, out int baud) || baud < 1)
            {
                SetStatus("请选择有效的 COM 端口并输入正整数波特率。");
                return;
            }
            serialProfile = new Profile
            {
                Kind = ConnectionKind.Serial, Device = port, Baud = baud,
                DataBits = (int)SerialDataBits.SelectedItem, Parity = (Parity)SerialParity.SelectedItem,
                StopBits = SerialStopBits.SelectedIndex switch { 1 => StopBits.OnePointFive, 2 => StopBits.Two, _ => StopBits.One },
                Handshake = (Handshake)SerialFlow.SelectedItem, Dtr = SerialDtr.IsChecked == true, Rts = SerialRts.IsChecked == true
            };
        }

        var open = new NetworkConnection(mode);
        connectionStream = ++nextStream;
        open.Received += (source, bytes) => LogPacket(false, source, bytes, mode switch
        {
            NetworkMode.Udp => null,
            NetworkMode.TcpServer => peerStreams[source],
            _ => connectionStream
        });
        open.PeerChanged += UpdatePeer;
        open.Ended += error => Dispatcher.BeginInvoke(new Action(() =>
            _ = StopAsync(open, error is null ? "对端已断开" : $"连接中断 · {error.Message}")));
        connection = open;
        UpdateControls();
        SetStatus(mode == NetworkMode.TcpClient ? "正在连接…" : "正在打开…");
        try
        {
            await open.StartAsync(local, localPort, host, remotePort, serialProfile);
            if (connection != open || disposed) return;
            sendLifetime = new CancellationTokenSource();
            ready = true;
            SetStatus($"{(mode == NetworkMode.TcpServer ? "监听中" : "已打开")} · 本地 {open.LocalAddress}");
            UpdateControls();
            Changed?.Invoke();
            open.BeginReceiving();
        }
        catch (Exception ex)
        {
            await StopAsync(open, $"打开失败 · {ex.Message}");
        }
    }

    private static bool TryPort(string value, bool allowZero, out int port) =>
        int.TryParse(value, out port) && port >= (allowZero ? 0 : 1) && port <= 65535;

    private void UpdatePeer(NetworkPeer peer, bool added)
    {
        if (added)
        {
            peerStreams.Add(peer.ToString(), ++nextStream);
            peers.Add(peer);
        }
        else
        {
            if (peerStreams.Remove(peer.ToString(), out long stream))
                EndStream(stream);
            peers.Remove(peer);
        }
        if (PeerSelector.SelectedItem is null && peers.Count > 0) PeerSelector.SelectedIndex = 0;
        UpdateControls();
    }

    private void PeerSelected(object sender, SelectionChangedEventArgs args)
    {
        if (PeerSelector is null || ConnectionButton is null) return;
        StopAuto();
        UpdateControls();
    }

    private void Send(object sender, RoutedEventArgs args) => TrySend();

    private void SendShortcut(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            args.Handled = true;
            TrySend();
        }
    }

    private void ToggleAuto(object sender, RoutedEventArgs args)
    {
        if (autoTimer.IsEnabled) { StopAuto(); return; }
        if (!SendButton.IsEnabled) return;
        if (!int.TryParse(Interval.Text, out var milliseconds) || milliseconds is < 10 or > 3600000)
        {
            SetStatus("自动发送间隔为 10–3600000 ms。");
            return;
        }
        autoTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        autoTimer.Start();
        AutoButton.Content = "停止自动发送";
        Interval.IsEnabled = false;
        TrySend();
    }

    private void TrySend()
    {
        if (!ready || connection is not { } open || sendWork is { IsCompleted: false }) return;
        var peer = PeerSelector.SelectedItem as NetworkPeer;
        var host = TargetHost.Text.Trim();
        var port = 0;
        try
        {
            if (Mode == NetworkMode.Udp && (host.Length == 0 || !TryPort(TargetPort.Text, false, out port)))
                throw new FormatException("请输入 UDP 目标主机和端口（1–65535）。");
            if (Mode == NetworkMode.TcpServer && peer is null)
                throw new FormatException("请选择已连接的客户端。");
            var bytes = NetworkPayload.Parse(SendInput.Text, (NetworkFormat)SendFormat.SelectedIndex, Newline.IsChecked == true);
            sendWork = SendAsync(open, peer, host, port, bytes, sendLifetime!.Token);
        }
        catch (FormatException ex) { StopAuto(); SetStatus(ex.Message); }
    }

    private async Task SendAsync(NetworkConnection open, NetworkPeer? peer, string host, int port, byte[] bytes,
        CancellationToken token)
    {
        try
        {
            var destination = await open.SendAsync(bytes, peer, host, port, token);
            if (connection == open) LogPacket(true, destination, bytes);
        }
        catch (Exception ex)
        {
            if (connection != open || token.IsCancellationRequested) return;
            StopAuto();
            SetStatus($"发送失败 · {ex.Message}");
        }
    }

    private void StopAuto()
    {
        autoTimer.Stop();
        AutoButton.Content = "自动发送";
        Interval.IsEnabled = true;
    }

    private Task StopAsync(NetworkConnection open, string status)
    {
        if (connection != open) return Task.CompletedTask;
        if (stopWork is { IsCompleted: false }) return stopWork;
        return stopWork = StopCoreAsync(open, status);
    }

    private async Task StopCoreAsync(NetworkConnection open, string status)
    {
        ready = false;
        StopAuto();
        sendLifetime?.Cancel();
        ConnectionButton.IsEnabled = false;
        UpdateControls();
        Changed?.Invoke();
        try
        {
            await open.DisposeAsync();
            if (sendWork is not null) await sendWork;
        }
        catch (Exception ex) { status = $"关闭失败 · {ex.Message}"; }
        finally
        {
            EndStream(connectionStream);
            foreach (long stream in peerStreams.Values) EndStream(stream);
            peerStreams.Clear();
            connection = null;
            sendLifetime?.Dispose();
            sendLifetime = null;
            peers.Clear();
            ConnectionButton.IsEnabled = true;
            UpdateControls();
            SetStatus(status);
        }
    }

    private void LogPacket(bool sent, string address, byte[] bytes, long? streamId = null)
    {
        if (sent) tx += bytes.Length;
        else rx += bytes.Length;
        var packet = new NetworkLogPacket(DateTimeOffset.Now, sent, address, bytes, streamId);
        if (!sent && !receiveLogStopping && receiveLog is { } capture && !capture.AppendBlock(packet.Time, address, bytes, streamId))
            StopOverloadedReceiveLog(capture);
        packets.Enqueue(packet);
        loggedBytes += bytes.Length;
        if (packets.Count > MaxLogEntries || (loggedBytes > MaxLogBytes && packets.Count > 1))
        {
            // Trim in batches so steady traffic does not replay the full log for each packet.
            while (packets.Count > 1 && (packets.Count > MaxLogEntries * 9 / 10 || loggedBytes > MaxLogBytes * 9 / 10))
                loggedBytes -= packets.Dequeue().Bytes.Length;
            RebuildDisplay();
        }
        else
            display.Append(packet);
        UpdateCounts();
        if (Follow.IsChecked == true && !followPending)
        {
            followPending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                followPending = false;
                if (!disposed && lines.Count > 0) Log.ScrollIntoView(lines[^1]);
            }));
        }
    }

    private void EndStream(long streamId)
    {
        display.EndStream(streamId);
        if (!receiveLogStopping && receiveLog is { } capture && !capture.EndStream(streamId))
            StopOverloadedReceiveLog(capture);
    }

    private void StopOverloadedReceiveLog(ReceiveLog capture)
    {
        receiveLogOverloaded = true;
        StopReceiveLog(capture);
    }

    private bool followPending;
    private NetworkFormat DisplayFormat => (NetworkFormat)ReceiveFormat.SelectedIndex;

    private void UpdateDisplay(object sender, RoutedEventArgs args)
    {
        if (Log is null || ReceiveFormat is null || Timestamp is null) return;
        RebuildDisplay();
    }

    private void RebuildDisplay()
    {
        display.Reset(DisplayFormat, Timestamp.IsChecked == true);
        var endedStreams = new HashSet<long>();
        foreach (var packet in packets)
        {
            display.Append(packet);
            if (packet.StreamId is { } id && (connection is null || id != connectionStream))
                endedStreams.Add(id);
        }
        endedStreams.ExceptWith(peerStreams.Values);
        foreach (long id in endedStreams) display.EndStream(id);
    }

    private void ClearLog(object sender, RoutedEventArgs args)
    {
        packets.Clear();
        display.Reset(DisplayFormat, Timestamp.IsChecked == true);
        loggedBytes = 0;
        ResetCounts(sender, args);
    }

    private void ResetCounts(object sender, RoutedEventArgs args)
    {
        tx = rx = 0;
        UpdateCounts();
    }

    private void CopyLog(object sender, ExecutedRoutedEventArgs args)
    {
        if (Log.SelectedItem is not string line) return;
        try { Clipboard.SetText(line); }
        catch (System.Runtime.InteropServices.COMException ex) { SetStatus(ex.Message); }
    }

    private async void ExportLog(object sender, RoutedEventArgs args)
    {
        if (lines.Count == 0) { SetStatus("没有可导出的收发记录。"); return; }
        var dialog = new SaveFileDialog { FileName = $"network-{DateTime.Now:yyyyMMdd-HHmmss}.txt", Filter = "文本日志 (*.txt)|*.txt" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            await File.WriteAllLinesAsync(dialog.FileName, lines.ToArray(), Encoding.UTF8);
            SetStatus($"已导出 · {dialog.FileName}");
        }
        catch (Exception ex) { SetStatus($"导出失败 · {ex.Message}"); }
    }

    private void ToggleReceiveLog(object sender, RoutedEventArgs args)
    {
        if (receiveLog is { } capture)
        {
            StopReceiveLog(capture);
            return;
        }

        var picker = new OpenFolderDialog { Title = "选择接收日志目录" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true || disposed) return;
        StartReceiveLog(picker.FolderName, (ReceiveLogRotation)LogRotation.SelectedIndex, DisplayFormat);
    }

    private void StartReceiveLog(string directory, ReceiveLogRotation rotation, NetworkFormat format)
    {
        var capture = new ReceiveLog(directory, rotation, format);
        receiveLog = capture;
        receiveLogStopping = receiveLogOverloaded = false;
        CaptureButton.Content = "停止保存接收数据";
        LogRotation.IsEnabled = false;
        SetCaptureStatus($"正在保存 · {format.ToString().ToUpperInvariant()} · {capture.DirectoryPath}");
        receiveLogWork = ObserveReceiveLogAsync(capture);
    }

    private void StopReceiveLog(ReceiveLog capture)
    {
        receiveLogStopping = true;
        CaptureButton.IsEnabled = false;
        SetCaptureStatus("正在写入剩余数据…");
        _ = capture.StopAsync();
    }

    private async Task ObserveReceiveLogAsync(ReceiveLog capture)
    {
        try
        {
            await capture.Completion;
            SetCaptureStatus(receiveLogOverloaded
                ? $"写入队列已满，自动保存已停止 · {capture.DirectoryPath}"
                : $"已停止保存 · {capture.DirectoryPath}");
        }
        catch (Exception ex) { SetCaptureStatus($"保存失败 · {ex.Message}"); }
        finally
        {
            receiveLog = null;
            CaptureButton.Content = "保存接收数据…";
            CaptureButton.IsEnabled = true;
            LogRotation.IsEnabled = true;
        }
    }

    private void SetCaptureStatus(string status)
    {
        CaptureStatus.Text = status;
        CaptureStatus.ToolTip = status;
    }

    private void UpdateCounts() => Counts.Text = $"接收 {rx:N0} B   发送 {tx:N0} B";
    private void SetStatus(string value)
    {
        ConnectionStatus.Text = value;
        ConnectionStatus.ToolTip = value;
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        if (connection is { } open) await StopAsync(open, "已关闭");
        if (connectionWork is not null) await connectionWork;
        if (receiveLog is { } capture) StopReceiveLog(capture);
        if (receiveLogWork is not null) await receiveLogWork;
    }
}
