using System.IO;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;

namespace MyShell.Workbench;

internal sealed record BackgroundSettings(string? Image = null, int Opacity = 32)
{
    private const string SettingsFile = "appearance.json";
    public static string DirectoryPath => Path.Combine(ProfileStore.Default.DirectoryPath, "Backgrounds");
    public string? ImagePath => Image is { Length: 68 } name &&
        name.EndsWith(".png", StringComparison.Ordinal) && name[..64].All(Uri.IsHexDigit)
        ? Path.Combine(DirectoryPath, name) : null;

    public static BackgroundSettings Load(ProfileStore store)
    {
        var settings = store.Read(SettingsFile, new BackgroundSettings());
        return settings with { Opacity = Math.Clamp(settings.Opacity, 0, 100) };
    }

    public void Save(ProfileStore store) => store.Write(SettingsFile, this);

    public static BitmapImage Decode(string path)
    {
        using var input = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 2560;
        bitmap.StreamSource = input;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    public static byte[] Encode(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var encoded = new MemoryStream();
        encoder.Save(encoded);
        return encoded.ToArray();
    }

    public static string Import(byte[] bytes)
    {
        string name = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() + ".png";
        Directory.CreateDirectory(DirectoryPath);
        string path = Path.Combine(DirectoryPath, name);
        if (File.Exists(path)) return name;

        string pending = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(pending, bytes);
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
        return name;
    }
}

internal sealed record TerminalBackdrop(string? Url, double Opacity, double Width, double Height, double X, double Y);
