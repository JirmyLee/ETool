using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using MyShell.Workbench;

namespace MyShell.Modules.Transfer;

internal sealed class TransferPage : IConnectionWorkspacePage
{
    private readonly Grid root = new();
    private readonly TextBox localPath = new(), remotePath = new();
    private readonly ListView localList = CreateList(), remoteList = CreateList();
    private readonly Button localUp, remoteUp;
    private readonly TextBlock status = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar progress = new() { Width = 136, Height = 5, Maximum = 100, Margin = new Thickness(8) };
    private readonly Button upload, download, cancel, connect, mkdir, rename, delete;
    private readonly Func<CancellationToken, Task<IRemoteFiles>> open;
    private readonly string endpoint;
    private string local = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private string? remote;
    private IRemoteFiles? files;
    private CancellationTokenSource? pending;
    private Task? running;
    private bool disposed;
    public string Title { get; }
    public FrameworkElement View => root;
    public bool Connected => files?.IsConnected == true;
    public event Action? Changed;
    public event Action? Focused;

    public TransferPage(string title, string endpoint, Func<CancellationToken, Task<IRemoteFiles>> open)
    {
        Title = title;
        this.endpoint = endpoint;
        this.open = open;
        root.SetResourceReference(Panel.BackgroundProperty, "TransferSurface");
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var tools = new WrapPanel { Margin = new Thickness(8, 5, 8, 5) };
        root.Children.Add(tools);
        connect = AddButton(tools, "连接", ToggleConnection);
        upload = AddButton(tools, "上传 →", () => Transfer(true));
        download = AddButton(tools, "← 下载", () => Transfer(false));
        AddButton(tools, "刷新", () => Run(RefreshAsync));
        mkdir = AddButton(tools, "新建远程目录", () => RemoteCommand("新建远程目录",
            (name, token) => files!.CreateDirectoryAsync(RemoteChild(name), token)));
        rename = AddButton(tools, "重命名", Rename);
        delete = AddButton(tools, "删除远程文件", Delete);
        cancel = AddButton(tools, "取消操作", () => pending?.Cancel());

        var panels = new Grid();
        panels.ColumnDefinitions.Add(new ColumnDefinition());
        panels.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        panels.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetRow(panels, 1);
        root.Children.Add(panels);
        panels.Children.Add(CreatePane("本地", localPath, localList, () => BrowseLocal(localPath.Text),
            () => BrowseLocal(Directory.GetParent(local)?.FullName ?? local), out localUp));
        var right = CreatePane("远程", remotePath, remoteList, () => BrowseRemote(remotePath.Text),
            () => BrowseRemote(remote is null ? null : remote.TrimEnd('/') + "/.."), out remoteUp);
        Grid.SetColumn(right, 2);
        panels.Children.Add(right);
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.SlateGray, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        Grid.SetColumn(splitter, 1);
        panels.Children.Add(splitter);

        var footer = new DockPanel { Margin = new Thickness(8, 3, 8, 3) };
        DockPanel.SetDock(progress, Dock.Right);
        footer.Children.Add(progress);
        footer.Children.Add(status);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        localList.SelectionChanged += (_, _) => UpdateControls();
        remoteList.SelectionChanged += (_, _) => UpdateControls();
        localList.MouseDoubleClick += (_, _) => { if (localList.SelectedItem is RemoteEntry { Directory: true } entry) BrowseLocal(entry.Path); };
        remoteList.MouseDoubleClick += (_, _) => { if (remoteList.SelectedItem is RemoteEntry { Directory: true } entry) BrowseRemote(entry.Path); };
        root.PreviewGotKeyboardFocus += (_, _) => Focused?.Invoke();
        root.PreviewMouseDown += (_, _) => Focused?.Invoke();
        localPath.TextChanged += (_, _) => UpdateControls();
        remotePath.TextChanged += (_, _) => UpdateControls();
        UpdateControls();
    }

    private static ListView CreateList()
    {
        var list = new ListView { SelectionMode = SelectionMode.Extended, Background = Brushes.Transparent,
            Foreground = Brushes.AliceBlue, BorderThickness = new Thickness(0) };
        var columns = new GridView();
        foreach (var (header, field, width) in new[] { ("名称", "Name", 178d), ("类型", "Type", 64d),
                     ("字节数", "Bytes", 88d), ("修改时间", "Modified", 130d) })
            columns.Columns.Add(new GridViewColumn { Header = header, Width = width,
                DisplayMemberBinding = new System.Windows.Data.Binding(field) { StringFormat = field == "Modified" ? "yyyy-MM-dd HH:mm" : null } });
        list.View = columns;
        return list;
    }

    private static DockPanel CreatePane(string title, TextBox path, ListView list, Action navigate, Action up, out Button upButton)
    {
        var pane = new DockPanel();
        var bar = new DockPanel { Margin = new Thickness(5) };
        DockPanel.SetDock(bar, Dock.Top);
        pane.Children.Add(bar);
        var label = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0) };
        DockPanel.SetDock(label, Dock.Left);
        bar.Children.Add(label);
        upButton = AddButton(bar, "↑", up);
        upButton.ToolTip = "上一级";
        DockPanel.SetDock(upButton, Dock.Right);
        path.KeyDown += (_, args) => { if (args.Key == Key.Enter) navigate(); };
        bar.Children.Add(path);
        pane.Children.Add(list);
        return pane;
    }

    private static Button AddButton(Panel panel, string label, Action action)
    {
        var button = new Button { Content = label };
        button.Click += (_, _) => action();
        panel.Children.Add(button);
        return button;
    }

    private void ToggleConnection()
    {
        if (Connected)
        {
            status.Text = CloseConnection() ?? "已断开";
            status.ToolTip = status.Text;
        }
        else
        {
            Start();
        }
    }

    private string? CloseConnection()
    {
        var previous = files;
        files = null;
        remote = null;
        remotePath.Clear();
        remoteList.ItemsSource = null;
        string? failure = null;
        try { previous?.Dispose(); }
        catch (Exception ex) { failure = ex.Message; }
        UpdateControls();
        Changed?.Invoke();
        return failure;
    }

    public void Start()
    {
        if (Connected || pending is not null || disposed) return;
        if (files is not null) CloseConnection();
        Run(async token =>
        {
            if (localList.ItemsSource is null) await LoadLocalAsync(local, token);
            var opened = await open(token);
            try
            {
                await LoadRemoteAsync(opened, null, token);
                token.ThrowIfCancellationRequested();
                files = opened;
                Changed?.Invoke();
            }
            catch
            {
                opened.Dispose();
                RestorePaths();
                throw;
            }
        });
    }

    private void Run(Func<CancellationToken, Task> action) => Run(async token =>
    {
        await action(token);
        return "就绪";
    });

    private void Run(Func<CancellationToken, Task<string>> action)
    {
        if (pending is not null || disposed) return;
        var source = new CancellationTokenSource();
        pending = source;
        progress.Value = 0;
        status.Text = "正在处理…";
        UpdateControls();
        running = RunCoreAsync(action, source);
    }

    private async Task RunCoreAsync(Func<CancellationToken, Task<string>> action, CancellationTokenSource source)
    {
        try { status.Text = await action(source.Token); }
        catch (OperationCanceledException) { status.Text = "已取消"; }
        catch (Exception ex) { status.Text = ex.Message; }
        finally
        {
            if (files is not null && !Connected)
            {
                string? cleanupError = CloseConnection();
                status.Text += " · 连接已断开，可重新连接。";
                if (cleanupError is not null) status.Text += " · " + cleanupError;
            }
            status.ToolTip = status.Text;
            pending = null;
            source.Dispose();
            UpdateControls();
        }
    }

    private void UpdateControls()
    {
        bool idle = !disposed && pending is null, ready = idle && Connected;
        bool localCurrent = localPath.Text == local;
        bool remoteCurrent = remote is not null && remotePath.Text == remote;
        connect.Content = Connected ? "断开" : "连接";
        connect.IsEnabled = idle;
        localPath.IsEnabled = localUp.IsEnabled = idle;
        remotePath.IsEnabled = remoteUp.IsEnabled = ready;
        upload.IsEnabled = ready && localCurrent && remoteCurrent &&
            localList.SelectedItems.OfType<RemoteEntry>().Any(item => !item.Directory);
        download.IsEnabled = ready && localCurrent && remoteCurrent &&
            remoteList.SelectedItems.OfType<RemoteEntry>().Any(item => !item.Directory);
        mkdir.IsEnabled = ready && remoteCurrent;
        rename.IsEnabled = mkdir.IsEnabled && remoteList.SelectedItems.Count == 1;
        delete.IsEnabled = rename.IsEnabled && remoteList.SelectedItem is RemoteEntry { Directory: false };
        cancel.IsEnabled = pending is not null && !disposed;
    }

    private void BrowseLocal(string path) => Navigate(token => LoadLocalAsync(path, token));
    private void BrowseRemote(string? path)
    {
        if (files is not { } client || string.IsNullOrWhiteSpace(path)) return;
        Navigate(token =>
        {
            if (path.Any(char.IsControl)) throw new ArgumentException("远程路径不能包含控制字符。");
            string resolved = path.StartsWith('/') || remote is null ? path : remote.TrimEnd('/') + "/" + path;
            return LoadRemoteAsync(client, resolved, token);
        });
    }

    private void Navigate(Func<CancellationToken, Task> action) => Run(async token =>
    {
        try { await action(token); }
        finally { RestorePaths(); }
    });

    private void RestorePaths()
    {
        localPath.Text = local;
        remotePath.Text = remote ?? "";
    }

    private async Task LoadLocalAsync(string path, CancellationToken token)
    {
        var full = Path.GetFullPath(path, local);
        var result = await Task.Run(() => new DirectoryInfo(full).EnumerateFileSystemInfos().Select(item =>
        {
            token.ThrowIfCancellationRequested();
            return new RemoteEntry(item.Name, item.FullName, item is DirectoryInfo,
                item is FileInfo file ? file.Length : 0, item.LastWriteTime);
        }).ToArray(), token);
        token.ThrowIfCancellationRequested();
        local = full;
        localPath.Text = local;
        localList.ItemsSource = Sort(result);
    }

    private static RemoteEntry[] Sort(IEnumerable<RemoteEntry> entries) =>
        entries.OrderByDescending(item => item.Directory).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    private async Task LoadRemoteAsync(IRemoteFiles client, string? path, CancellationToken token)
    {
        var next = await client.ChangeDirectoryAsync(path, token);
        var entries = await client.ListAsync(next, token);
        token.ThrowIfCancellationRequested();
        remote = next;
        remotePath.Text = next;
        remoteList.ItemsSource = Sort(entries);
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        await LoadLocalAsync(local, token);
        if (files is { } client) await LoadRemoteAsync(client, remote, token);
    }

    private void Transfer(bool uploading)
    {
        var client = files;
        if (client is null || !(uploading ? upload : download).IsEnabled) return;
        var items = (uploading ? localList : remoteList).SelectedItems.OfType<RemoteEntry>().Where(item => !item.Directory).ToArray();
        if (items.Length == 0) return;
        Run(async token =>
        {
            int transferred = 0;
            try
            {
                for (; transferred < items.Length; transferred++)
                {
                    token.ThrowIfCancellationRequested();
                    var item = items[transferred];
                    int completed = transferred;
                    var reporter = new Progress<double>(value =>
                    {
                        if (pending?.Token == token && !disposed && !token.IsCancellationRequested && double.IsFinite(value))
                            progress.Value = (completed * 100 + Math.Clamp(value, 0, 100)) / items.Length;
                    });
                    status.Text = $"{transferred + 1}/{items.Length}  {item.Name}";
                    if (uploading) await client.UploadAsync(item.Path, RemoteChild(item.Name), reporter, token);
                    else await DownloadAsync(client, item, reporter, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return $"已取消 · 已完成 {transferred}/{items.Length}";
            }
            catch (Exception ex)
            {
                return $"已完成 {transferred}/{items.Length} · {ex.Message}";
            }

            progress.Value = 100;
            try { await RefreshAsync(token); }
            catch (Exception ex) { return $"已完成 {transferred}/{items.Length} · 刷新失败 · {ex.Message}"; }
            return $"已完成 {transferred}/{items.Length}";
        });
    }

    private async Task DownloadAsync(IRemoteFiles client, RemoteEntry item, IProgress<double> reporter, CancellationToken token)
    {
        if (item.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || item.Name.EndsWith('.') ||
            item.Name.EndsWith(' ') || item.Name is "." or "..")
            throw new IOException("此远程文件名无法保存为 Windows 文件。");
        string destination = Path.Combine(local, item.Name);
        if (File.Exists(destination)) throw new IOException($"本地文件已存在：{item.Name}");
        string partial = Path.Combine(local, $".myshell-{Guid.NewGuid():N}.part");
        try
        {
            await client.DownloadAsync(item, partial, reporter, token);
            token.ThrowIfCancellationRequested();
            File.Move(partial, destination);
        }
        finally { File.Delete(partial); }
    }

    private string RemoteChild(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Any(char.IsControl) || name.Contains('/') || name.Contains((char)92))
            throw new ArgumentException("请输入有效的单个文件或目录名。");
        return (remote ?? "/").TrimEnd('/') + "/" + name;
    }

    private void RemoteCommand(string caption, Func<string, CancellationToken, Task> action)
    {
        if (!mkdir.IsEnabled || files is not { } client || Window.GetWindow(root) is not { } owner) return;
        var name = TransferDialog.PromptName(owner, caption);
        if (name is null) return;
        Run(async token => { await action(name, token); await LoadRemoteAsync(client, remote, token); });
    }

    private void Rename()
    {
        if (remoteList.SelectedItem is RemoteEntry item)
            RemoteCommand("重命名 · " + item.Name, (name, token) => files!.RenameAsync(item, RemoteChild(name), token));
    }

    private void Delete()
    {
        if (!delete.IsEnabled || files is not { } client || remoteList.SelectedItem is not RemoteEntry item) return;
        if (MessageBox.Show(Window.GetWindow(root), $"确定删除此远程文件？\n\n{endpoint}\n{item.Path}", "删除远程文件",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Run(async token => { await client.DeleteFileAsync(item.Path, token); await LoadRemoteAsync(client, remote, token); });
    }

    public void Activate() => localList.Focus();

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        pending?.Cancel();
        if (running is not null) await running;
        if (CloseConnection() is { } error) throw new IOException(error);
    }
}
