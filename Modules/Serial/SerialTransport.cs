using System.Globalization;
using System.IO;
using System.IO.Ports;
using MyShell.Modules.Terminal;

namespace MyShell.Modules.Serial;

internal sealed class SerialTransport : ITerminalTransport
{
    private readonly SerialPort port;

    public SerialTransport(Profile profile)
    {
        port = new SerialPort(profile.Device, profile.Baud, profile.Parity, profile.DataBits, profile.StopBits)
        {
            Handshake = profile.Handshake,
            DtrEnable = profile.Dtr,
            ReadTimeout = 250,
            WriteTimeout = 2000
        };
        if (profile.Handshake is not (Handshake.RequestToSend or Handshake.RequestToSendXOnXOff))
            port.RtsEnable = profile.Rts;
        try { port.Open(); }
        catch (UnauthorizedAccessException ex)
        {
            port.Dispose();
            throw new IOException($"无法打开 {profile.Device}，端口可能已被其他程序或会话占用。", ex);
        }
        catch { port.Dispose(); throw; }
    }

    public Stream Stream => port.BaseStream;
    public int Read(byte[] buffer) => port.Read(buffer, 0, buffer.Length);
    public void Write(byte[] buffer) => port.Write(buffer, 0, buffer.Length);
    public void Resize(uint cols, uint rows) { }
    public void Dispose() => port.Dispose();
}

internal static class SerialDevice
{
    public static string[] List() => SerialPort.GetPortNames()
        .OrderBy(port => Number(port) ?? int.MaxValue)
        .ThenBy(port => port, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public static string? Normalize(string port) =>
        Number(port.Trim()) is { } number ? $"COM{number}" : null;

    private static int? Number(string port) =>
        port.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
        int.TryParse(port.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number > 0
            ? number : null;
}
