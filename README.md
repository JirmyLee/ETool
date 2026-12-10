# ETool

ETool 是一个 Windows 通信工具，把 SSH 和串口终端、TCP／UDP 调试、文件传输放到同一个工作区。适合在连接设备、查看日志和收发文件之间频繁切换的场景。

## 下载与运行

从 [GitHub Releases](https://github.com/JirmyLee/ETool/releases/latest) 下载 `ETool-win-x64.zip`，完整解压后双击 `ETool\ETool.exe`。保留整个目录即可携带和复制程序。

发布包自带 .NET 桌面运行时。SSH 和串口终端使用系统的 Microsoft Edge WebView2。Windows 11 自带该组件，缺少它的 Windows 10 电脑可以安装 [WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)。USB 串口需由 Windows 识别并分配 COM 端口。

## 功能

- **SSH 与串口终端**。支持多标签、左右或上下分屏、保存常用会话、终端搜索、关键词高亮和会话日志。SSH 支持密码、私钥和键盘交互认证。
- **串口／网络调试**。支持 TCP 客户端、TCP 服务端、UDP 和串口。可用 ASCII 或 HEX 查看收发记录，支持定时发送、追加 CRLF、导出记录和保存接收日志。
- **文件传输**。支持 SFTP、FTP 和 FTPS，可在双栏中浏览本地与远程目录，进行上传、下载和远程文件管理。
- **工作区外观**。支持自定义全局背景与透明度。终端采用 DejaVu Sans Mono 10 pt。

## 从源码构建

需要 Windows、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 和 [Node.js](https://nodejs.org/)（含 npm）。在仓库根目录运行以下命令。

```powershell
npm ci
dotnet build MyShell.csproj -c Release
dotnet publish MyShell.csproj -c Release
```

发布文件位于 `bin\Publish\`。需要直接从源码启动时，可运行 `dotnet run --project MyShell.csproj`。会话、背景和主机密钥记录保存在本机的 `%LOCALAPPDATA%\MyShell`。

## 许可与第三方组件

ETool 自有源码采用 [MIT 许可证](LICENSE)。

项目基于 WPF 和 WebView2，使用 [xterm.js](https://github.com/xtermjs/xterm.js) 渲染终端、[SSH.NET](https://github.com/sshnet/SSH.NET) 实现 SSH 和 SFTP，以及 [FluentFTP](https://github.com/robinrodricks/FluentFTP) 实现 FTP 和 FTPS。

随源码附带的 DejaVu Sans Mono 字体遵循 [字体许可](Terminal/fonts/LICENSE_DEJAVU)。第三方依赖各自适用原有许可，分发包内的声明见 `Licenses`、`Terminal\vendor` 和 `Terminal\fonts`。
