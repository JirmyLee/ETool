using System.IO;
using MyShell.Modules.Terminal;

namespace MyShell.Workbench;

internal sealed class SessionSettings(ProfileStore store)
{
    public const string SessionsFile = "sessions.json";
    public const string HostKeysFile = "host-keys.json";
    public const string BackupFile = SessionsFile + ".bak";

    public string SessionsPath => Path.Combine(store.DirectoryPath, SessionsFile);

    public Profile[] ReadProfiles(out string? revision) => ReadProfiles(SessionsFile, out revision);

    private Profile[] ReadProfiles(string name, out string? revision)
    {
        var profiles = store.Read(name, Array.Empty<Profile>(), out revision);
        if (profiles.Any(profile => profile is null || !profile.IsValid()) ||
            profiles.Select(profile => profile.Id).Distinct().Count() != profiles.Length)
            throw new InvalidDataException($"{name} 包含无效或重复的会话。");
        return profiles;
    }

    public string SaveProfiles(Profile[] profiles, string? revision) =>
        store.Replace(SessionsFile, profiles, revision, BackupFile);

    public Dictionary<string, string> ReadHostKeys(out string? revision)
    {
        var keys = store.Read(HostKeysFile, new Dictionary<string, string>(StringComparer.Ordinal), out revision);
        if (keys.Values.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException($"{HostKeysFile} 包含空指纹。");
        return keys;
    }

    public string SaveHostKeys(Dictionary<string, string> keys, string? revision) =>
        store.Replace(HostKeysFile, keys, revision);

    public (Profile[] Profiles, string? CurrentRevision) InspectBackup()
    {
        var profiles = ReadProfiles(BackupFile, out var backupRevision);
        if (backupRevision is null) throw new FileNotFoundException("没有可恢复的会话备份。", BackupFile);
        return (profiles, store.ReadRevision(SessionsFile));
    }

    public string RestoreProfiles(Profile[] profiles, string? currentRevision) =>
        store.Replace(SessionsFile, profiles, currentRevision,
            $"sessions.before-restore-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bak");
}
