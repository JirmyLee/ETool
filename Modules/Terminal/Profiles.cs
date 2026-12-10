using System.IO;
using System.IO.Ports;
using System.Text;
using System.Text.Json;

namespace MyShell.Modules.Terminal;

internal enum ConnectionKind { Ssh, Serial }
internal enum SshAuthentication { Password, PrivateKey, KeyboardInteractive }
internal enum SerialEnter { CR, LF, CRLF }
internal sealed record HighlightRule(string Pattern, bool Regex, bool CaseSensitive, string Color, string? Background = null);

internal sealed record Profile
{
    public const int DefaultScrollback = 20_000;
    public static IReadOnlyList<int> BaudRatePresets { get; } =
        Array.AsReadOnly(new[] { 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600, 3000000 });
    public Guid Id { get; init; } = Guid.NewGuid();
    public bool Pinned { get; init; }
    public ConnectionKind Kind { get; init; }
    public string Name { get; init; } = "";
    public string Host { get; init; } = "";
    public int Port { get; init; } = 22;
    public string Username { get; init; } = "";
    public SshAuthentication Authentication { get; init; }
    public string KeyPath { get; init; } = "";
    public string Device { get; init; } = "";
    public int Baud { get; init; } = 115200;
    public int DataBits { get; init; } = 8;
    public Parity Parity { get; init; }
    public StopBits StopBits { get; init; } = StopBits.One;
    public Handshake Handshake { get; init; }
    public SerialEnter Enter { get; init; }
    public bool LocalEcho { get; init; }
    public bool ConvertEol { get; init; }
    public bool Dtr { get; init; }
    public bool Rts { get; init; }
    public string EncodingName { get; init; } = "utf-8";
    public int ScrollbackLines { get; init; } = DefaultScrollback;
    public HighlightRule[] HighlightRules { get; init; } = [];
    public string AutoLog { get; init; } = "";
    public string Endpoint => Kind == ConnectionKind.Ssh ? $"{Username}@{Host}:{Port}" : $"{Device} · {Baud}";
    public string Display => $"{(Kind == ConnectionKind.Ssh ? "SSH" : "串口")}  {Name}";
    public string KeyIdentity => $"[{Host.ToUpperInvariant()}]:{Port}";
    public Encoding GetEncoding() => Encoding.GetEncoding(EncodingName);
}

internal sealed class ProfileStore
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyShell");

    public static T Read<T>(string name, T fallback)
    {
        var path = Path.Combine(DataDirectory, name);
        if (!File.Exists(path))
            return fallback;
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? fallback;
    }

    public static void Write<T>(string name, T value)
    {
        Directory.CreateDirectory(DataDirectory);
        var path = Path.Combine(DataDirectory, name);
        var pending = Path.Combine(DataDirectory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }
}
