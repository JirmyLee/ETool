using System.IO.Ports;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace MyShell.Modules.Terminal;

internal sealed class ConnectionDialog : Window
{
    private readonly Profile source;
    private readonly StackPanel fields = new();
    private readonly TextBox name;
    private readonly TextBox encoding;
    private readonly ComboBox scrollback;
    private readonly TextBox log;
    private readonly PasswordBox secret = new();
    private readonly TextBox? host, user, port, key;
    private readonly ComboBox? auth, device, baud, data, parity, stop, flow, enter;
    private readonly CheckBox? echo, newline, dtr, rts;
    private readonly CheckBox save = new() { Content = "保存到会话列表", Foreground = Brushes.Gainsboro, IsChecked = true };
    private readonly TextBlock error = new() { Foreground = Brushes.LightSalmon, TextWrapping = TextWrapping.Wrap };
    public Profile? Result { get; private set; }
    public string Secret => secret.Password;
    public bool Save => save.IsChecked == true;

    public ConnectionDialog(Window owner, Profile profile, bool edit)
    {
        source = profile;
        Owner = owner;
        Title = edit ? "编辑会话" : profile.Kind == ConnectionKind.Ssh ? "新建 SSH 会话" : "新建串口会话";
        Width = 490;
        SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Min(760, SystemParameters.WorkArea.Height - 20);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(26, 33, 30));
        Foreground = Brushes.Gainsboro;
        ResizeMode = ResizeMode.NoResize;
        var root = new DockPanel { Margin = new Thickness(20) };
        Content = root;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        root.Children.Add(actions);
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(12, 4, 12, 4) };
        var accept = new Button { Content = edit ? "保存" : "保存并连接", IsDefault = true, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 4, 12, 4) };
        if (!edit) save.Checked += (_, _) => accept.Content = "保存并连接";
        if (!edit) save.Unchecked += (_, _) => accept.Content = "连接";
        accept.Click += (_, _) => Accept();
        actions.Children.Add(cancel);
        actions.Children.Add(accept);
        root.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        name = TextField("会话名称", profile.Name);
        if (profile.Kind == ConnectionKind.Ssh)
        {
            host = TextField("主机", profile.Host);
            port = TextField("端口", profile.Port.ToString());
            user = TextField("用户名", profile.Username);
            auth = Choice("认证方式", Enum.GetValues<SshAuthentication>(), profile.Authentication);
            key = TextField("私钥文件", profile.KeyPath, "浏览", () =>
            {
                var dialog = new OpenFileDialog { Title = "选择 SSH 私钥" };
                if (dialog.ShowDialog(this) == true) key!.Text = dialog.FileName;
            });
            var secretRow = Add("密码 / 私钥口令", secret);
            var keyRow = (FrameworkElement)((Panel)key.Parent).Parent;
            void UpdateAuth()
            {
                keyRow.Visibility = auth.SelectedItem is SshAuthentication.PrivateKey ? Visibility.Visible : Visibility.Collapsed;
                secretRow.Visibility = edit || auth.SelectedItem is SshAuthentication.KeyboardInteractive ? Visibility.Collapsed : Visibility.Visible;
            }
            auth.SelectionChanged += (_, _) => UpdateAuth();
            UpdateAuth();
        }
        else
        {
            var ports = SerialPort.GetPortNames().OrderBy(port =>
                int.TryParse(port.AsSpan(3), out int number) ? number : int.MaxValue).ToArray();
            string selectedPort = profile.Device.Length == 0 && ports.Length == 1 ? ports[0] : profile.Device;
            device = Choice("串口", ports, selectedPort, editable: true);
            baud = Choice("波特率", Profile.BaudRatePresets, profile.Baud, editable: true);
            baud.IsTextSearchEnabled = false;
            baud.ToolTip = "选择预设或输入自定义波特率（bps）";
            data = Choice("数据位", new[] { 5, 6, 7, 8 }, profile.DataBits);
            parity = Choice("校验", Enum.GetValues<Parity>(), profile.Parity);
            stop = Choice("停止位", new[] { StopBits.One, StopBits.OnePointFive, StopBits.Two }, profile.StopBits);
            flow = Choice("流控", Enum.GetValues<Handshake>(), profile.Handshake);
            enter = Choice("回车发送", Enum.GetValues<SerialEnter>(), profile.Enter);
            echo = Check("本地回显", profile.LocalEcho);
            newline = Check("收到 LF 时同时回车", profile.ConvertEol);
            dtr = Check("DTR", profile.Dtr);
            rts = Check("RTS", profile.Rts);
        }
        encoding = TextField("字符编码", profile.EncodingName);
        scrollback = Choice("滚动历史行数", new[] { Profile.DefaultScrollback, 50_000, 100_000 }, profile.ScrollbackLines);
        log = TextField("自动录制", profile.AutoLog, "选择", () =>
        {
            if (SelectLog(this) is { } path) log!.Text = path;
        });
        if (!edit) fields.Children.Add(save);
        fields.Children.Add(error);
    }

    private DockPanel Add(string label, FrameworkElement control)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var caption = new TextBlock { Text = label, Width = 122, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(caption, Dock.Left);
        row.Children.Add(caption);
        row.Children.Add(control);
        fields.Children.Add(row);
        return row;
    }

    private TextBox TextField(string label, string value, string? action = null, Action? click = null)
    {
        var box = new TextBox { Text = value, MinHeight = 24 };
        var input = new DockPanel();
        if (action is not null)
        {
            var button = new Button { Content = action, Margin = new Thickness(6, 0, 0, 0) };
            DockPanel.SetDock(button, Dock.Right);
            button.Click += (_, _) => click?.Invoke();
            input.Children.Add(button);
        }
        input.Children.Add(box);
        Add(label, input);
        return box;
    }

    private ComboBox Choice<T>(string label, IEnumerable<T> values, T selected, bool editable = false)
    {
        var box = new ComboBox { ItemsSource = values, SelectedItem = selected, IsEditable = editable, MinHeight = 24 };
        if (editable) box.Text = selected?.ToString() ?? "";
        Add(label, box);
        return box;
    }

    private CheckBox Check(string text, bool enabled)
    {
        var box = new CheckBox { Content = text, Foreground = Brushes.Gainsboro, IsChecked = enabled, Margin = new Thickness(0, 0, 0, 5) };
        fields.Children.Add(box);
        return box;
    }

    private void Accept()
    {
        try
        {
            var profile = source with
            {
                Name = name.Text.Trim(), EncodingName = encoding.Text.Trim(), AutoLog = log.Text.Trim(),
                ScrollbackLines = scrollback.SelectedItem is int lines ? lines : Profile.DefaultScrollback
            };
            _ = profile.GetEncoding();
            if (profile.AutoLog.Length > 0 && !System.IO.Path.IsPathFullyQualified(profile.AutoLog))
                throw new ArgumentException("请输入完整的日志文件路径。");
            if (source.Kind == ConnectionKind.Ssh)
            {
                if (string.IsNullOrWhiteSpace(host!.Text) || string.IsNullOrWhiteSpace(user!.Text) ||
                    !int.TryParse(port!.Text, out int number) || number is < 1 or > 65535)
                    throw new ArgumentException("请填写主机、用户名和有效端口。");
                var method = (SshAuthentication)auth!.SelectedItem;
                if (method == SshAuthentication.PrivateKey && !System.IO.File.Exists(key!.Text.Trim()))
                    throw new ArgumentException("请选择有效的私钥文件。");
                profile = profile with { Host = host.Text.Trim(), Username = user!.Text.Trim(), Port = number,
                    Authentication = method, KeyPath = method == SshAuthentication.PrivateKey ? key!.Text.Trim() : "" };
            }
            else
            {
                var portName = device!.Text.Trim().ToUpperInvariant();
                if (!portName.StartsWith("COM", StringComparison.Ordinal) ||
                    !int.TryParse(portName.AsSpan(3), System.Globalization.NumberStyles.None, null, out int serialNumber) || serialNumber <= 0)
                    throw new ArgumentException("请选择或填写串口号，例如 COM3。");
                if (!int.TryParse(baud!.Text, out int rate) || rate <= 0)
                    throw new ArgumentException("请输入正整数波特率（bps）。");
                profile = profile with { Device = $"COM{serialNumber}", Baud = rate, DataBits = (int)data!.SelectedItem,
                    Parity = (Parity)parity!.SelectedItem, StopBits = (StopBits)stop!.SelectedItem,
                    Handshake = (Handshake)flow!.SelectedItem, Enter = (SerialEnter)enter!.SelectedItem,
                    LocalEcho = echo!.IsChecked == true, ConvertEol = newline!.IsChecked == true,
                    Dtr = dtr!.IsChecked == true, Rts = rts!.IsChecked == true };
            }
            Result = profile with { Name = profile.Name.Length == 0 ? profile.Endpoint : profile.Name };
            DialogResult = true;
        }
        catch (ArgumentException ex) { error.Text = ex.Message; }
    }

    public static string? SelectLog(Window owner)
    {
        var dialog = new SaveFileDialog
        {
            Title = "选择会话日志",
            Filter = "UTF-8 文本 (*.txt)|*.txt|原始字节 (*.bin)|*.bin",
            FileName = $"ETool-{DateTime.Now:yyyyMMdd-HHmmss}",
            OverwritePrompt = false
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    public static string? Prompt(Window owner, string title, string label)
    {
        var dialog = new Window { Owner = owner, Title = title, Width = 440, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(16) };
        var input = new PasswordBox { Margin = new Thickness(0, 8, 0, 10) };
        var button = new Button { Content = "确定", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(10, 4, 10, 4) };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(input);
        panel.Children.Add(button);
        button.Click += (_, _) => dialog.DialogResult = true;
        dialog.Content = panel;
        dialog.Loaded += (_, _) => input.Focus();
        return dialog.ShowDialog() == true ? input.Password : null;
    }
}
