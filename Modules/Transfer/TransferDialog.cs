using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MyShell.Modules.Terminal;

namespace MyShell.Modules.Transfer;

internal sealed class TransferDialog : Window
{
    private readonly ComboBox protocol = new() { ItemsSource = Enum.GetValues<TransferProtocol>(), SelectedIndex = 0 };
    private readonly TextBox host = new(), port = new() { Text = "22" }, user = new();
    private readonly PasswordBox password = new();
    public Profile? Profile { get; private set; }
    public TransferProtocol Protocol => (TransferProtocol)protocol.SelectedItem;
    public string Password => password.Password;

    public TransferDialog(Window owner)
    {
        Owner = owner;
        Title = "新建文件传输连接";
        Width = 390;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(16) };
        Content = panel;
        AddField(panel, "协议", protocol);
        AddField(panel, "主机", host);
        AddField(panel, "端口", port);
        AddField(panel, "用户名", user);
        AddField(panel, "密码", password);
        var error = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(error);
        protocol.SelectionChanged += (_, _) => port.Text = Protocol == TransferProtocol.Sftp ? "22" : "21";
        AddActions(panel, "连接", () =>
        {
            string address = host.Text.Trim(), username = user.Text.Trim();
            if (address.Length == 0 || username.Length == 0 || address.Any(char.IsControl) || username.Any(char.IsControl)
                || !int.TryParse(port.Text, out int number) || number is < 1 or > 65535)
            {
                error.Text = "请输入主机、用户名和有效端口。";
                return;
            }
            if (Protocol != TransferProtocol.Sftp && password.Password.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                error.Text = "FTP 密码不能包含换行或空字符。";
                return;
            }
            Profile = new Profile { Host = address, Username = username, Port = number, Name = address };
            DialogResult = true;
        });
    }

    public static string? PromptName(Window owner, string title)
    {
        var dialog = new Window { Owner = owner, Title = title, Width = 360, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(16) };
        dialog.Content = panel;
        var input = new TextBox();
        AddField(panel, "名称", input);
        AddActions(panel, "确定", () => dialog.DialogResult = true);
        dialog.Loaded += (_, _) => input.Focus();
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private static void AddField(Panel panel, string label, Control control)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        row.Children.Add(new TextBlock { Text = label, Width = 64, VerticalAlignment = VerticalAlignment.Center });
        control.MinHeight = 24;
        System.Windows.Automation.AutomationProperties.SetName(control, label);
        row.Children.Add(control);
        panel.Children.Add(row);
    }

    private static void AddActions(Panel panel, string label, Action accept)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 62 });
        var button = new Button { Content = label, IsDefault = true, MinWidth = 62, Margin = new Thickness(8, 0, 0, 0) };
        button.Click += (_, _) => accept();
        row.Children.Add(button);
        panel.Children.Add(row);
    }
}
