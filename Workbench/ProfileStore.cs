using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyShell.Workbench;

internal sealed class ProfileStore(string directory)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static ProfileStore Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyShell"));

    public string DirectoryPath { get; } = Path.GetFullPath(directory);

    public T Read<T>(string name, T fallback) => Read(name, fallback, out _);

    public T Read<T>(string name, T fallback, out string? revision)
    {
        revision = ReadFile(Path.Combine(DirectoryPath, name));
        return revision is null ? fallback : JsonSerializer.Deserialize<T>(revision)
            ?? throw new InvalidDataException($"{name} 文件内容为空。");
    }

    public string? ReadRevision(string name) => ReadFile(Path.Combine(DirectoryPath, name));

    public void Write<T>(string name, T value) => Commit(name, value, null, checkRevision: false, backupName: null);

    public string Replace<T>(string name, T value, string? revision, string? backupName = null) =>
        Commit(name, value, revision, checkRevision: true, backupName);

    private static string? ReadFile(string path)
    {
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private string Commit<T>(string name, T value, string? revision, bool checkRevision, string? backupName)
    {
        Directory.CreateDirectory(DirectoryPath);
        string path = Path.Combine(DirectoryPath, name);
        string updated = JsonSerializer.Serialize(value, JsonOptions);
        string lockName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, $"ETool.Config.{lockName}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2)))
                throw new IOException($"{name} 正在由另一个窗口保存，请重试。");
        }
        catch (AbandonedMutexException) { /* The lock is acquired. Recheck the file before writing. */ }

        try
        {
            if (checkRevision && !string.Equals(ReadFile(path), revision, StringComparison.Ordinal))
                throw new ConfigChangedException($"{name} 已由另一个窗口或程序修改，请核对后重试。");

            string pending = Path.Combine(DirectoryPath, $"{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(pending, updated);
                if (backupName is not null && revision is not null)
                    File.Replace(pending, path, Path.Combine(DirectoryPath, backupName));
                else
                    File.Move(pending, path, overwrite: true);
            }
            finally { File.Delete(pending); }
            return updated;
        }
        finally { mutex.ReleaseMutex(); }
    }
}

internal sealed class ConfigChangedException(string message) : IOException(message);
