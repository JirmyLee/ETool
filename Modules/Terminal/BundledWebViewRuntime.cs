using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using MyShell.Workbench;

namespace MyShell.Modules.Terminal;

internal static class BundledWebViewRuntime
{
    private static readonly SemaphoreSlim extractionGate = new(1);
    private static string? cachedPath;

    public static async Task<string?> FindAsync()
    {
        string adjacentRuntime = Path.Combine(AppContext.BaseDirectory, "WebView2Runtime");
        if (IsRuntime(adjacentRuntime)) return adjacentRuntime;

        string archive = Path.Combine(AppContext.BaseDirectory, "WebView2Runtime.tar.xz");
        if (!File.Exists(archive)) return null;

        await extractionGate.WaitAsync();
        try
        {
            if (cachedPath is not null && IsRuntime(cachedPath)) return cachedPath;
            using var input = File.OpenRead(archive);
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(input));
            string cacheRoot = Path.Combine(ProfileStore.Default.DirectoryPath, "WebView2FixedRuntime");
            string destination = Path.Combine(cacheRoot, hash);
            if (!IsRuntime(destination))
                await ExtractAsync(archive, destination);
            return cachedPath = destination;
        }
        finally { extractionGate.Release(); }
    }

    private static bool IsRuntime(string path) =>
        File.Exists(Path.Combine(path, "msedgewebview2.exe")) &&
        File.Exists(Path.Combine(path, "msedge.dll")) &&
        File.Exists(Path.Combine(path, "msedge_renderer.dll"));

    private static async Task ExtractAsync(string archive, string destination)
    {
        string pending = destination + "." + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(pending);
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (string arg in new[] { "-xf", archive, "-C", pending })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException("无法启动 Windows 解压工具。");
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            string error = (await errors).Trim();
            if (process.ExitCode != 0 || !IsRuntime(pending))
                throw new IOException(error.Length == 0 ? "WebView2 运行时解压失败。" : $"WebView2 运行时解压失败 · {error}");

            try { Directory.Move(pending, destination); }
            catch (IOException) when (IsRuntime(destination)) { }
        }
        finally
        {
            try { Directory.Delete(pending, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
