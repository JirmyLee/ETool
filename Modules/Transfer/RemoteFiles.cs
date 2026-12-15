using System.IO;
using FluentFTP;
using MyShell.Modules.Terminal;
using Renci.SshNet;

namespace MyShell.Modules.Transfer;

internal enum TransferProtocol { Sftp, Ftp, Ftps }
internal sealed record RemoteEntry(string Name, string Path, bool Directory, long Size, DateTime Modified)
{
    public string Type => Directory ? "文件夹" : "文件";
    public string Bytes => Directory ? "" : Size.ToString("N0");
}
internal interface IRemoteFiles : IDisposable
{
    bool IsConnected { get; }
    Task<string> ChangeDirectoryAsync(string? path, CancellationToken token);
    Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken token);
    Task DownloadAsync(RemoteEntry entry, string local, IProgress<double> progress, CancellationToken token);
    Task UploadAsync(string local, string remote, IProgress<double> progress, CancellationToken token);
    Task CreateDirectoryAsync(string path, CancellationToken token);
    Task RenameAsync(RemoteEntry entry, string path, CancellationToken token);
    Task DeleteFileAsync(string path, CancellationToken token);
}

internal sealed class SftpFiles(SftpClient client) : IRemoteFiles
{
    public bool IsConnected => client.IsConnected;

    public async Task<string> ChangeDirectoryAsync(string? path, CancellationToken token)
    {
        if (path is not null) await client.ChangeDirectoryAsync(path, token);
        return client.WorkingDirectory;
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken token)
    {
        var items = new List<RemoteEntry>();
        await foreach (var file in client.ListDirectoryAsync(path, token))
        {
            if (file.Name is "." or "..") continue;
            items.Add(new RemoteEntry(file.Name, file.FullName, file.IsDirectory, file.Length, file.LastWriteTime));
        }
        return items;
    }

    public async Task DownloadAsync(RemoteEntry entry, string local, IProgress<double> progress, CancellationToken token)
    {
        await using var file = File.Create(local);
        await client.DownloadFileAsync(entry.Path, file,
            new TransferProgress<DownloadFileProgressReport>(p => progress.Report(Percent(p.TotalBytesDownloaded, entry.Size))), token);
    }

    public async Task UploadAsync(string local, string remote, IProgress<double> progress, CancellationToken token)
    {
        if (await client.ExistsAsync(remote, token))
            throw new IOException("远程目标已存在。");
        await using var file = File.OpenRead(local);
        await RemoteUpload.StageAsync(remote, client.DeleteFileAsync, async pending =>
        {
            await using (var target = await client.OpenAsync(pending, FileMode.CreateNew, FileAccess.Write, token))
            {
                var buffer = new byte[65536];
                int count;
                while ((count = await file.ReadAsync(buffer.AsMemory(), token)) != 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, count), token);
                    progress.Report(Percent(file.Position, file.Length));
                }
                await target.FlushAsync(token);
            }
            if ((await client.GetAttributesAsync(pending, token)).Size != file.Length)
                throw new IOException("远程文件大小与源文件不一致。");
            token.ThrowIfCancellationRequested();
            if (await client.ExistsAsync(remote, token))
                throw new IOException("远程目标已存在。");
            await client.RenameFileAsync(pending, remote, token);
        });
    }

    private static double Percent(double bytes, long total) => total > 0 ? bytes * 100.0 / total : 0;
    public Task CreateDirectoryAsync(string path, CancellationToken token) => client.CreateDirectoryAsync(path, token);
    public async Task RenameAsync(RemoteEntry entry, string path, CancellationToken token)
    {
        if (await client.ExistsAsync(path, token)) throw new IOException("远程目标已存在。");
        await client.RenameFileAsync(entry.Path, path, token);
    }

    public Task DeleteFileAsync(string path, CancellationToken token) => client.DeleteFileAsync(path, token);
    public void Dispose() => client.Dispose();
}

internal sealed class FtpFiles(AsyncFtpClient client) : IRemoteFiles
{
    public static async Task<FtpFiles> ConnectAsync(Profile profile, string password, bool encrypted, CancellationToken token)
    {
        var client = new AsyncFtpClient(profile.Host, profile.Username, password, profile.Port, new FtpConfig
        {
            EncryptionMode = encrypted ? FtpEncryptionMode.Explicit : FtpEncryptionMode.None,
            DataConnectionEncryption = encrypted,
            ConnectTimeout = 15000,
            ReadTimeout = 15000,
            DataConnectionConnectTimeout = 15000,
            DataConnectionReadTimeout = 15000
        });
        try
        {
            await client.Connect(token);
            return new FtpFiles(client);
        }
        catch { client.Dispose(); throw; }
    }

    public bool IsConnected => client.IsConnected;

    public async Task<string> ChangeDirectoryAsync(string? path, CancellationToken token)
    {
        if (path is not null) await client.SetWorkingDirectory(path, token);
        return await client.GetWorkingDirectory(token);
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken token) =>
        (await client.GetListing(path, token)).Where(item => item.Name is not ("." or ".."))
            .Select(item => new RemoteEntry(item.Name, item.FullName, item.Type == FtpObjectType.Directory, item.Size, item.Modified))
            .ToArray();

    public async Task DownloadAsync(RemoteEntry entry, string local, IProgress<double> progress, CancellationToken token)
    {
        var result = await client.DownloadFile(local, entry.Path, FtpLocalExists.Overwrite, FtpVerify.None,
            new TransferProgress<FtpProgress>(p => progress.Report(p.Progress)), token);
        if (result != FtpStatus.Success) throw new IOException("FTP 下载失败。");
    }

    public async Task UploadAsync(string local, string remote, IProgress<double> progress, CancellationToken token)
    {
        if (await client.FileExists(remote, token))
            throw new IOException("远程目标已存在。");
        long expectedSize = new FileInfo(local).Length;
        await RemoteUpload.StageAsync(remote, DeleteTemporaryAsync, async pending =>
        {
            var result = await client.UploadFile(local, pending, FtpRemoteExists.NoCheck, false, FtpVerify.None,
                new TransferProgress<FtpProgress>(p => progress.Report(p.Progress)), token);
            if (result != FtpStatus.Success) throw new IOException("FTP 上传失败。");
            // Some FTP servers do not support SIZE. FluentFTP still checks the transfer reply.
            long size = await client.GetFileSize(pending, -1, token);
            if (size >= 0 && size != expectedSize)
                throw new IOException("远程文件大小与源文件不一致。");
            token.ThrowIfCancellationRequested();
            if (!await client.MoveFile(pending, remote, FtpRemoteExists.Skip, token))
                throw new IOException("无法提交上传文件，远程目标可能已存在。");
        });
    }

    private async Task DeleteTemporaryAsync(string path, CancellationToken token)
    {
        if (await client.FileExists(path, token)) await client.DeleteFile(path, token);
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken token)
    {
        if (!await client.CreateDirectory(path, false, token)) throw new IOException("无法创建远程目录。");
    }

    public async Task RenameAsync(RemoteEntry entry, string path, CancellationToken token)
    {
        bool success = entry.Directory
            ? await client.MoveDirectory(entry.Path, path, FtpRemoteExists.Skip, token)
            : await client.MoveFile(entry.Path, path, FtpRemoteExists.Skip, token);
        if (!success) throw new IOException("无法重命名，目标可能已存在。");
    }

    public Task DeleteFileAsync(string path, CancellationToken token) => client.DeleteFile(path, token);
    public void Dispose() => client.Dispose();
}

internal sealed class TransferProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

internal static class RemoteUpload
{
    public static async Task StageAsync(string remote, Func<string, CancellationToken, Task> delete,
        Func<string, Task> uploadAndCommit)
    {
        string pending = remote[..(remote.LastIndexOf('/') + 1)] + $".etool-{Guid.NewGuid():N}.part";
        try { await uploadAndCommit(pending); }
        catch (Exception failure)
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await delete(pending, cleanup.Token);
            }
            catch (Renci.SshNet.Common.SftpPathNotFoundException) { }
            catch (Exception cleanupFailure)
            {
                throw new IOException($"{failure.Message} · 无法清理远程临时文件 {pending} · {cleanupFailure.Message}", failure);
            }
            throw;
        }
    }
}
