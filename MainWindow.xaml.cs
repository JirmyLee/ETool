using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MyShell.Modules.Network;
using MyShell.Modules.Terminal;
using MyShell.Modules.Transfer;
using MyShell.Workbench;

namespace MyShell;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<Profile> profiles = new();
    private readonly Workspace workspace;
    private readonly ProfileStore store;
    private readonly SessionSettings sessionSettings;
    private string? profilesError, hostKeysError;
    private readonly HashSet<Task> closingPages = new();
    private Dictionary<string, string> hostKeys = new(StringComparer.Ordinal);
    private bool closing;
    private bool allowClose;
    private bool changingRecording;
    private bool sessionsLoaded;
    private string? hostKeysRevision, sessionsRevision;
    private BackgroundSettings background = new();
    private BitmapSource? backgroundImage;
    private string? backgroundUrl;
    private double backgroundOpacity;
    private TerminalSession? Terminal => workspace.Current as TerminalSession;

    public MainWindow() : this(ProfileStore.Default) { }

    internal MainWindow(ProfileStore store)
    {
        this.store = store;
        sessionSettings = new SessionSettings(store);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        InitializeComponent();
        workspace = new Workspace(Terminals, Pane1, Tabs, PaneBody1, Empty, Pane2, TabsTwo, PaneBody2, EmptyPane,
            PaneSplitter, (Brush)FindResource("PanelLine"), (Brush)FindResource("PaneAccent"), CreateTabMenu);
        workspace.Changed += Refresh;
        Profiles.ItemsSource = profiles;
        RefreshProfileActions();
        Refresh();
        LoadProfiles();
        LoadHostKeys();
        Refresh();
        try
        {
            background = BackgroundSettings.Load(store);
            var path = background.ImagePath;
            ApplyBackground(path is not null && File.Exists(path) ? BackgroundSettings.Decode(path) : null,
                background.Image, background.Opacity);
        }
        catch (Exception ex) { Report(ex); }
        ShellSurface.LayoutUpdated += (_, _) => UpdateTerminalBackdrops();
        PreviewKeyDown += ReconnectShortcut;
        Closing += CloseWindowAsync;
    }

    private void NewSsh(object sender, RoutedEventArgs e) => Create(ConnectionKind.Ssh, EmptyPane.IsAncestorOf((DependencyObject)sender));
    private void NewSerial(object sender, RoutedEventArgs e) => Create(ConnectionKind.Serial, EmptyPane.IsAncestorOf((DependencyObject)sender));

    private void OpenNetwork(object sender, RoutedEventArgs e)
    {
        var page = new NetworkPage();
        AttachPage(page);
    }

    private void OpenTransfer(object sender, RoutedEventArgs e)
    {
        if (Terminal is { Profile.Kind: ConnectionKind.Ssh } session)
        {
            var credential = session.TransferCredential ?? Credential(session.Profile);
            if (credential is not null) OpenTransfer(session.Profile, credential, TransferProtocol.Sftp);
            return;
        }
        OpenTransferDialog(sender, e);
    }

    private void OpenTransferDialog(object sender, RoutedEventArgs e)
    {
        var dialog = new TransferDialog(this);
        if (dialog.ShowDialog() == true && dialog.Profile is { } profile)
            OpenTransfer(profile, dialog.Password, dialog.Protocol);
    }

    private void OpenTransfer(Profile profile, string secret, TransferProtocol protocol)
    {
        var page = new TransferPage($"{protocol.ToString().ToUpperInvariant()}  {profile.Name}", profile.Endpoint, token => Task.Run<IRemoteFiles>(async () =>
        {
            if (protocol != TransferProtocol.Sftp)
                return await FtpFiles.ConnectAsync(profile, secret, protocol == TransferProtocol.Ftps, token);
            var client = await SshConnection.ConnectAsync(profile, secret,
                (algorithm, key) => Dispatcher.Invoke(() => CheckHost(profile, algorithm, key)),
                question => Dispatcher.Invoke(() => closing ? null : ConnectionDialog.Prompt(this, profile.Name, question)),
                info => new Renci.SshNet.SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(15) }, token);
            return new SftpFiles(client);
        }, token));
        AttachPage(page);
        page.Start();
    }

    private void AttachPage(IConnectionWorkspacePage page)
    {
        page.Changed += () => workspace.SetConnectionState(page, page.Connected);
        page.Focused += () => workspace.SelectFromView(page);
        workspace.Add(page);
        workspace.SetConnectionState(page, page.Connected);
    }

    private void ToggleSavedSessions(object sender, RoutedEventArgs e) =>
        SavedSessionsPane.Visibility = ShowSavedSessions.IsChecked ? Visibility.Visible : Visibility.Collapsed;

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void ToggleMaximizeWindow(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private void ConfigureBackground(object sender, RoutedEventArgs e)
    {
        var previous = background;
        var previousImage = backgroundImage;
        var image = previousImage;
        string? name = previous.Image;
        byte[]? pendingImage = null;
        string? previewUrl = null;
        var dialog = new Window
        {
            Owner = this, Title = "全局背景", Width = 390, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(15, 29, 42)), Foreground = Foreground,
            ShowInTaskbar = false
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        dialog.Content = panel;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        var browse = new Button { Content = "选择图片…", Padding = new Thickness(9, 3, 9, 3) };
        var reset = new Button { Content = "恢复默认", Margin = new Thickness(6, 0, 0, 0), Padding = browse.Padding };
        buttons.Children.Add(browse);
        buttons.Children.Add(reset);
        panel.Children.Add(buttons);
        var caption = new TextBlock();
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = previous.Opacity, TickFrequency = 1,
            IsSnapToTickEnabled = true, Margin = new Thickness(0, 5, 0, 10) };
        System.Windows.Automation.AutomationProperties.SetName(slider, "背景图片不透明度");
        panel.Children.Add(caption);
        panel.Children.Add(slider);
        var error = new TextBlock { Foreground = Brushes.LightSalmon, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(error);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = browse.Padding };
        var save = new Button { Content = "保存", IsDefault = true, Padding = browse.Padding, Margin = new Thickness(6, 0, 0, 0) };
        controls.Children.Add(cancel);
        controls.Children.Add(save);
        panel.Children.Add(controls);

        void Preview()
        {
            caption.Text = $"图片不透明度  {slider.Value:0}%";
            slider.IsEnabled = image is not null;
            ApplyBackground(image, name, (int)slider.Value, previewUrl);
        }
        slider.ValueChanged += (_, _) => Preview();
        browse.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "选择全局背景图片", CheckFileExists = true,
                Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.ico|所有文件|*.*" };
            if (picker.ShowDialog(dialog) != true) return;
            try
            {
                var selected = BackgroundSettings.Decode(picker.FileName);
                var encoded = BackgroundSettings.Encode(selected);
                previewUrl = "data:image/png;base64," + Convert.ToBase64String(encoded);
                pendingImage = encoded;
                image = selected;
                error.Text = "";
                if (slider.Value == 0) slider.Value = new BackgroundSettings().Opacity;
                Preview();
            }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        reset.Click += (_, _) =>
        {
            image = null;
            name = null;
            pendingImage = null;
            previewUrl = null;
            slider.Value = new BackgroundSettings().Opacity;
            error.Text = "";
            Preview();
        };
        save.Click += (_, _) =>
        {
            try
            {
                var selected = new BackgroundSettings(
                    pendingImage is null ? name : BackgroundSettings.Import(pendingImage), (int)slider.Value);
                selected.Save(store);
                background = selected;
                ApplyBackground(image, selected.Image, selected.Opacity);
                dialog.DialogResult = true;
            }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        Preview();
        if (dialog.ShowDialog() != true)
            ApplyBackground(previousImage, previous.Image, previous.Opacity);
    }

    private void ApplyBackground(BitmapSource? image, string? name, int opacity, string? previewUrl = null)
    {
        backgroundImage = image;
        backgroundUrl = previewUrl ?? (image is not null && name is not null ? $"https://background.myshell.local/{name}" : null);
        backgroundOpacity = opacity / 100.0;
        WorkspaceBackground.ImageSource = image;
        WorkspaceBackground.Opacity = backgroundOpacity;
        bool showWallpaper = image is not null && opacity > 0;
        var surfaces = (ResourceDictionary)Resources["WallpaperSurfaces"];
        var merged = Resources.MergedDictionaries;
        if (showWallpaper && !merged.Contains(surfaces)) merged.Add(surfaces);
        else if (!showWallpaper) merged.Remove(surfaces);
        ShellSurface.Background = showWallpaper ? Brushes.Black : (Brush)FindResource("WorkspaceTint");
        UpdateTerminalBackdrops();
    }

    private void UpdateTerminalBackdrops()
    {
        double width = ShellSurface.ActualWidth, height = ShellSurface.ActualHeight;
        if (width <= 0 || height <= 0) return;
        if (backgroundImage is not { } image || backgroundOpacity == 0)
        {
            foreach (var page in workspace.Pages.OfType<TerminalSession>())
                page.SetBackdrop(null);
            return;
        }
        double scale = Math.Max(width / image.Width, height / image.Height);
        double imageWidth = image.Width * scale, imageHeight = image.Height * scale;
        foreach (var page in workspace.Pages.OfType<TerminalSession>())
        {
            if (!page.View.IsVisible) continue;
            var origin = page.View.TranslatePoint(new Point(), ShellSurface);
            page.SetBackdrop(new TerminalBackdrop(backgroundUrl, backgroundOpacity, imageWidth, imageHeight,
                (width - imageWidth) / 2 - origin.X, (height - imageHeight) / 2 - origin.Y));
        }
    }

    private void Create(ConnectionKind kind, bool otherPane)
    {
        var profile = new Profile { Kind = kind };
        var dialog = new ConnectionDialog(this, profile, edit: false);
        if (dialog.ShowDialog() != true || dialog.Result is not { } result) return;
        if (dialog.Save)
        {
            if (SaveProfiles(profiles.Append(result))) Profiles.SelectedItem = result;
        }
        OpenInPane(result, dialog.Secret, otherPane);
    }

    private void SaveCurrentSession(object sender, RoutedEventArgs e)
    {
        if (Terminal is not { } terminal || profiles.Any(profile => profile.Id == terminal.Profile.Id)) return;
        if (!SaveProfiles(profiles.Append(terminal.Profile))) return;
        Profiles.SelectedItem = terminal.Profile;
    }

    private void PinSession(object sender, RoutedEventArgs e)
    {
        if (Terminal is not { } terminal) return;
        var saved = profiles.FirstOrDefault(profile => profile.Id == terminal.Profile.Id);
        if (saved is { Pinned: true }) return;
        var pinned = (saved ?? terminal.Profile) with { Pinned = true };
        var updated = saved is null ? profiles.Append(pinned)
            : profiles.Select(profile => profile.Id == pinned.Id ? pinned : profile);
        if (SaveProfiles(updated)) Profiles.SelectedItem = pinned;
    }

    private void UnpinSession(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: Profile pinned })
            SaveProfiles(profiles.Select(profile => profile.Id == pinned.Id ? profile with { Pinned = false } : profile));
    }

    private void RefreshQuickSessions() => QuickSessions.ItemsSource = profiles.Where(profile => profile.Pinned).ToArray();

    private void ConnectQuickSession(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Profile profile } && Credential(profile) is { } secret)
            Open(profile, secret);
    }

    private bool SaveProfiles(IEnumerable<Profile> entries)
    {
        var updated = entries.ToArray();
        var selectedId = (Profiles.SelectedItem as Profile)?.Id;
        if (!sessionsLoaded)
        {
            LoadProfiles();
            MessageBox.Show(this, sessionsLoaded ? "会话列表已重新载入，请核对后重试。"
                : $"无法读取会话配置。原文件已保留。\n{sessionSettings.SessionsPath}",
                "无法保存会话", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        try
        {
            sessionsRevision = sessionSettings.SaveProfiles(updated, sessionsRevision);
            ApplyProfiles(updated, selectedId);
            return true;
        }
        catch (Exception ex)
        {
            if (ex is ConfigChangedException) LoadProfiles();
            MessageBox.Show(this, ex.Message, "无法保存会话", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void RestoreProfiles(object sender, RoutedEventArgs e)
    {
        try
        {
            var (backup, currentRevision) = sessionSettings.InspectBackup();
            if (MessageBox.Show(this, $"从备份恢复 {backup.Length} 条会话？当前配置会另存一份。",
                "恢复已保存会话", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            sessionSettings.RestoreProfiles(backup, currentRevision);
            LoadProfiles();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "无法恢复会话", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LoadProfiles()
    {
        sessionsLoaded = false;
        try
        {
            var loaded = sessionSettings.ReadProfiles(out var revision);
            sessionsRevision = revision;
            sessionsLoaded = true;
            profilesError = null;
            ApplyProfiles(loaded, (Profiles.SelectedItem as Profile)?.Id);
        }
        catch (Exception ex)
        {
            profilesError = $"无法读取会话配置 {SessionSettings.SessionsFile} · {ex.Message}";
            Refresh();
        }
    }

    private void ApplyProfiles(Profile[] updated, Guid? selectedId)
    {
        profiles.Clear();
        foreach (var profile in updated) profiles.Add(profile);
        Profiles.SelectedItem = updated.FirstOrDefault(profile => profile.Id == selectedId);
        RefreshQuickSessions();
        Refresh();
    }

    private bool LoadHostKeys()
    {
        try
        {
            var loaded = sessionSettings.ReadHostKeys(out var revision);
            hostKeys = loaded;
            hostKeysRevision = revision;
            hostKeysError = null;
            return true;
        }
        catch (Exception ex)
        {
            hostKeysError = $"无法读取主机密钥 {SessionSettings.HostKeysFile} · {ex.Message}";
            Refresh();
            return false;
        }
    }

    private void ConnectSaved(object sender, RoutedEventArgs e)
    {
        if (Profiles.SelectedItem is Profile profile && Credential(profile) is { } secret)
            Open(profile, secret);
    }

    private void ProfileKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ConnectSaved(sender, e);
    }

    private void ProfileSelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshProfileActions();

    private void RefreshProfileActions()
    {
        bool selected = Profiles.SelectedItem is Profile;
        ConnectProfileButton.IsEnabled = selected;
        EditProfileButton.IsEnabled = selected;
        RemoveProfileButton.IsEnabled = selected;
    }

    private void EditProfile(object sender, RoutedEventArgs e)
    {
        var old = (sender as MenuItem)?.DataContext as Profile ?? Profiles.SelectedItem as Profile;
        if (old is null) return;
        var dialog = new ConnectionDialog(this, old, edit: true);
        if (dialog.ShowDialog() == true && dialog.Result is { } result)
            SaveProfiles(profiles.Select(profile => profile.Id == old.Id ? result : profile));
    }

    private void RemoveProfile(object sender, RoutedEventArgs e)
    {
        if (Profiles.SelectedItem is Profile old)
            SaveProfiles(profiles.Where(profile => profile.Id != old.Id));
    }

    private string? Credential(Profile profile)
    {
        if (profile.Kind == ConnectionKind.Serial || profile.Authentication == SshAuthentication.KeyboardInteractive)
            return "";
        return ConnectionDialog.Prompt(this, profile.Name, profile.Authentication == SshAuthentication.PrivateKey
            ? "私钥口令（未加密私钥可留空）" : "SSH 密码");
    }

    private void Open(Profile profile, string secret) => OpenInPane(profile, secret, false);

    private void OpenInPane(Profile profile, string secret, bool otherPane)
    {
        var session = new TerminalSession(profile,
            (algorithm, fingerprint) => Dispatcher.Invoke(() => CheckHost(profile, algorithm, fingerprint)),
            question => Dispatcher.Invoke(() => closing ? null : ConnectionDialog.Prompt(this, profile.Name, question)));
        session.Changed += () =>
        {
            workspace.SetConnectionState(session, session.Online);
            if (ReferenceEquals(Terminal, session)) Refresh();
        };
        session.Focused += () => workspace.SelectFromView(session);
        session.ReconnectRequested += () =>
        {
            if (ReferenceEquals(Terminal, session)) ReconnectCurrent();
        };
        session.HighlightRulesChanged += rules =>
        {
            var saved = profiles.FirstOrDefault(item => item.Id == session.Profile.Id);
            if (saved is not null && !SaveProfiles(profiles.Select(item =>
                    item.Id == saved.Id ? item with { HighlightRules = rules } : item)))
                return;
            foreach (var open in workspace.Pages.OfType<TerminalSession>().Where(item => item.Profile.Id == session.Profile.Id))
                open.SetHighlightRules(rules);
        };
        workspace.Add(session, otherPane);
        workspace.SetConnectionState(session, session.Online);
        session.Connect(secret);
    }

    private bool CheckHost(Profile profile, string algorithm, string fingerprint)
    {
        if (closing) return false;
        if (!LoadHostKeys())
        {
            MessageBox.Show(this, hostKeysError, "无法验证主机密钥", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        string key = $"{algorithm} {fingerprint}";
        if (hostKeys.TryGetValue(profile.KeyIdentity, out string? expected))
        {
            if (key == expected) return true;
            MessageBox.Show(this, $"主机密钥已变化，连接已拒绝。\n\n{profile.Endpoint}\n\n已保存　{expected}\n收到　{key}",
                "主机密钥变化", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (MessageBox.Show(this, $"{profile.Endpoint}\n\n{algorithm}\nSHA256 指纹　{fingerprint}\n\n请核对服务器指纹。是否信任并保存？",
            "首次连接", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return false;
        if (!LoadHostKeys()) return false;
        if (hostKeys.TryGetValue(profile.KeyIdentity, out expected)) return key == expected;
        try
        {
            var updated = new Dictionary<string, string>(hostKeys) { [profile.KeyIdentity] = key };
            hostKeysRevision = sessionSettings.SaveHostKeys(updated, hostKeysRevision);
            hostKeys = updated;
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "无法保存主机密钥", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void Refresh()
    {
        var terminal = Terminal;
        var split = workspace.Layout;
        SplitLeftRight.IsChecked = split == SplitLayout.SideBySide;
        SplitTopBottom.IsChecked = split == SplitLayout.Stacked;
        SinglePane.IsChecked = split == SplitLayout.Single;
        PinSessionButton.IsEnabled = terminal is not null && !profiles.Any(profile => profile.Id == terminal.Profile.Id && profile.Pinned);
        PinSessionButton.ToolTip = terminal is null || PinSessionButton.IsEnabled ? "添加当前会话到快捷栏" : "当前会话已在快捷栏";
        SearchButton.IsEnabled = HighlightButton.IsEnabled = TimestampButton.IsEnabled = terminal is { ViewReady: true };
        TimestampButton.IsChecked = terminal?.ShowTimestamps == true;
        SaveSessionButton.IsEnabled = terminal is not null && !profiles.Any(profile => profile.Id == terminal.Profile.Id);
        SaveSessionButton.ToolTip = terminal is null ? "选中 SSH 或串口终端标签后可保存会话"
            : SaveSessionButton.IsEnabled ? "保存当前会话到会话列表"
            : "当前会话已保存，可在 视图(V) → 已保存会话 中查看";
        ReconnectButton.IsEnabled = terminal is { CanReconnect: true };
        DisconnectButton.IsEnabled = terminal is { InUse: true };
        RecordButton.IsEnabled = !changingRecording && terminal is { Online: true };
        StopLogButton.IsEnabled = terminal is { Recording: true };
        OpenLogButton.IsEnabled = terminal?.LogPath is not null;
        RecordLabel.Text = terminal is { Recording: true }
            ? terminal.Paused ? "继续日志" : "暂停日志" : "保存到日志";
        RecordGlyph.Text = terminal is { Recording: true }
            ? terminal.Paused ? "\uE768" : "\uE769" : "\uE74E";
        RecordGlyph.Foreground = new System.Windows.Media.SolidColorBrush(terminal is { Recording: true, Paused: false }
            ? System.Windows.Media.Color.FromRgb(246, 125, 133) : System.Windows.Media.Color.FromRgb(213, 225, 239));
        RecordButton.ToolTip = terminal is { Recording: true }
            ? terminal.Paused ? "继续写入会话日志" : "暂停写入会话日志" : "保存当前终端文本及后续输出，或从现在起录制原始字节";
        Status.Text = terminal?.Status ?? profilesError ?? hostKeysError ?? "就绪";
        Status.ToolTip = string.Join(Environment.NewLine,
            new[] { Status.Text, profilesError, hostKeysError }.OfType<string>().Distinct());
        Details.Text = terminal is null ? "" : $"{terminal.Profile.Endpoint}  ·  {terminal.Profile.EncodingName}" +
            (terminal.Recording ? terminal.Paused ? "  ·  录制已暂停" : "  ·  正在录制" : "");
        Details.ToolTip = terminal?.LogPath;
    }

    private void SearchTerminal(object sender, RoutedEventArgs e) => Terminal?.ShowSearch();
    private void EditHighlightRules(object sender, RoutedEventArgs e) => Terminal?.EditHighlightRules();
    private void ToggleTerminalTimestamps(object sender, RoutedEventArgs e)
    {
        if (Terminal is not { ViewReady: true } terminal) return;
        bool enabled = TimestampButton.IsChecked == true;
        if (terminal.ShowTimestamps == enabled) return;
        terminal.SetShowTimestamps(enabled);
        terminal.Activate();
    }
    private void ChangeLayout(object sender, RoutedEventArgs e)
    {
        workspace.SetLayout(sender == SplitLeftRight ? SplitLayout.SideBySide
            : sender == SplitTopBottom ? SplitLayout.Stacked : SplitLayout.Single);
        Refresh();
    }

    private ContextMenu CreateTabMenu(IWorkspacePage page)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu"), HasDropShadow = false };
        var item = new MenuItem { Header = "在另一窗格显示", DataContext = page, Style = (Style)FindResource("DarkMenuEntry") };
        item.Click += (_, _) =>
        {
            workspace.ShowInOtherPane(page);
            Refresh();
        };
        menu.Items.Add(item);
        return menu;
    }

    private void Reconnect(object sender, RoutedEventArgs e) => ReconnectCurrent();

    private void ReconnectShortcut(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.R || Keyboard.Modifiers != ModifierKeys.Control || Terminal is not { CanReconnect: true }) return;
        e.Handled = true;
        if (!e.IsRepeat) ReconnectCurrent();
    }

    private void ReconnectCurrent()
    {
        if (!closing && Terminal is { CanReconnect: true } terminal && Credential(terminal.Profile) is { } secret)
            terminal.Connect(secret);
    }

    private async void Disconnect(object sender, RoutedEventArgs e)
    {
        if (Terminal is { } terminal) await RunUiAsync(terminal.DisconnectAsync);
    }

    private async void ToggleRecording(object sender, RoutedEventArgs e)
    {
        if (changingRecording || Terminal is not { Online: true } terminal) return;
        changingRecording = true;
        Refresh();
        try
        {
            if (terminal.Recording) await RunUiAsync(terminal.ToggleLogAsync);
            else if (ConnectionDialog.SelectLog(this) is { } path && terminal.Online)
                await RunUiAsync(() => terminal.StartLogAsync(path));
        }
        finally
        {
            changingRecording = false;
            Refresh();
        }
    }

    private async void StopRecording(object sender, RoutedEventArgs e)
    {
        if (Terminal is { } terminal) await RunUiAsync(terminal.StopLogAsync);
    }

    private async void OpenLog(object sender, RoutedEventArgs e)
    {
        if (Terminal is not { LogPath: not null } terminal) return;
        try
        {
            if (await terminal.GetFlushedLogPathAsync() is not { } path) return;
            if (Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path } });
            else
                Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"" });
        }
        catch (Exception ex) { Report(ex); }
    }

    private async void CloseTab(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: IWorkspacePage page }) return;
        e.Handled = true;
        var disposal = workspace.CloseAsync(page);
        closingPages.Add(disposal);
        try { await RunUiAsync(() => disposal); }
        finally { closingPages.Remove(disposal); }
    }

    private async void CloseWindowAsync(object? sender, CancelEventArgs e)
    {
        if (allowClose || (!workspace.Pages.Any() && closingPages.Count == 0)) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        IsEnabled = false;
        await Task.Yield();
        await RunUiAsync(() => Task.WhenAll(closingPages.ToArray().Concat(workspace.Pages.ToArray().Select(workspace.CloseAsync))));
        allowClose = true;
        Close();
    }

    private async Task RunUiAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { Report(ex); }
    }

    private void Report(Exception ex) => Status.Text = ex.Message;
}
