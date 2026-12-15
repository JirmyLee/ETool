# ETool

ETool 是一款嵌入式开发小软件，集成了嵌入式开发常用的 SSH 和串口终端、TCP／UDP 网络调试工具，以及 FTP 文件传输等工具。连接设备、查看日志和传输文件都可以在同一个工作区完成。多标签和分屏也方便在联调时同时查看设备输出和网络收发记录。

## 界面预览

未连接时，可从首页新建 SSH 或串口会话。

![ETool 未连接时的首页](docs/home.png)

在「视图 → 背景设置」可选择自己的背景图片并调整不透明度。背景会覆盖整个窗口，包括标题栏、工具栏和分屏工作区。

在「视图」菜单中可选择左右分屏或上下分屏，同时查看终端与调试助手。拖动两侧之间的分隔条即可调整区域大小。

![ETool 左右分屏，左侧串口终端，右侧 TCP 调试助手](docs/main-window.png)

## 下载与运行

从 [GitHub Releases](https://github.com/JirmyLee/ETool/releases/latest) 下载 `ETool-win-x64.zip`，完整解压后双击 `ETool\ETool.exe`。保留整个目录即可携带和复制程序。

发布包自带 .NET 桌面运行时。SSH 和串口终端使用系统的 Microsoft Edge WebView2。Windows 11 自带该组件，缺少它的 Windows 10 电脑可以安装 [WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)。USB 串口需由 Windows 识别并分配 COM 端口。

## 功能

- **SSH 与串口终端**。支持多标签、左右或上下分屏、保存常用会话、终端搜索、关键词高亮和会话日志。首次向某个 TXT 文件保存时，会写入普通终端缓冲区仍保留的历史，再追加可读文本。TXT 会移除终端控制序列，回车覆盖也会保存成独立的记录行。同一标签再次使用该文件时继续追加，BIN 则从开始录制时保留收到的原始字节。开启工具栏的「时间戳」后，终端和 TXT 日志可按行显示精确到毫秒的本地时间。SSH 支持密码、私钥和键盘交互认证。
- **串口／网络调试**。支持 TCP 客户端、TCP 服务端、UDP 和串口。接收日志默认按 UTF-8 文本分行显示，也可切换严格 ASCII 或按字节块显示的 HEX。右键单击日志行可复制，选中日志行后也可按 Ctrl+C。保存接收数据时，文本模式保留设备的换行，TCP 服务端为每个客户端单独建文件。HEX 模式保留每个接收块的时间、来源和字节数，适合按块追溯 UDP 和多连接数据。切换显示格式会用最近保留的收发数据重建界面。
- **文件传输**。支持 SFTP、FTP 和 FTPS，可在双栏中浏览本地与远程目录，进行上传、下载和远程文件管理。输入新路径后按回车确认。上传完成后才会提交正式文件名，取消或失败时会尝试清理远程临时文件。
- **工作区外观**。支持自定义全局背景与透明度。终端采用 DejaVu Sans Mono 10 pt。

## 从源码构建

需要 Windows、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 和 [Node.js](https://nodejs.org/)（含 npm）。在仓库根目录运行以下命令。

```powershell
npm ci
dotnet build MyShell.csproj -c Release
dotnet publish MyShell.csproj -c Release
```

发布文件位于 `bin\Publish\`。需要直接从源码启动时，可运行 `dotnet run --project MyShell.csproj`。会话、背景和主机密钥记录保存在本机的 `%LOCALAPPDATA%\MyShell`。

成功保存会话时，应用保留上一版会话配置。可在「视图 → 恢复会话备份」恢复，恢复前的文件会另存一份。若发现另一个实例已修改会话列表，应用会重载列表并提示重新提交操作。

Windows 回归测试可在仓库根目录运行。

```powershell
dotnet run --project tests/ETool.Regression -c Release
# Run the optional WebView2 checks on a machine with the runtime installed.
dotnet run --project tests/ETool.Regression -c Release -- --webview
```

## 许可与第三方组件

ETool 自有源码采用 [MIT 许可证](LICENSE)。

项目基于 WPF 和 WebView2，使用 [xterm.js](https://github.com/xtermjs/xterm.js) 渲染终端、[SSH.NET](https://github.com/sshnet/SSH.NET) 实现 SSH 和 SFTP，以及 [FluentFTP](https://github.com/robinrodricks/FluentFTP) 实现 FTP 和 FTPS。

随源码附带的 DejaVu Sans Mono 字体遵循 [字体许可](Terminal/fonts/LICENSE_DEJAVU)。第三方依赖各自适用原有许可，分发包内的声明见 `Licenses`、`Terminal\vendor` 和 `Terminal\fonts`。
