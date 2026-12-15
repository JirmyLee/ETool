using System.IO;
using Renci.SshNet;

namespace MyShell.Modules.Terminal;

internal interface ITerminalTransport : IDisposable
{
    Stream Stream { get; }
    void Resize(uint cols, uint rows);
}

internal sealed class SshTransport : ITerminalTransport
{
    private readonly SshClient client;
    private readonly ShellStream shell;

    private SshTransport(SshClient client, ShellStream shell)
    {
        this.client = client;
        this.shell = shell;
    }

    public static async Task<SshTransport> OpenAsync(Profile profile, string secret,
        Func<string, string, bool> trust, Func<string, string?> prompt, uint cols, uint rows, CancellationToken cancellation)
    {
        var client = await SshConnection.ConnectAsync(profile, secret, trust, prompt, info => new SshClient(info), cancellation)
            .ConfigureAwait(false);
        try
        {
            return new SshTransport(client, client.CreateShellStream("xterm-256color", cols, rows, 0, 0, 32768));
        }
        catch { client.Dispose(); throw; }
    }

    public Stream Stream => shell;
    public void Resize(uint cols, uint rows) => shell.ChangeWindowSize(cols, rows, 0, 0);
    public void Dispose()
    {
        try { shell.Dispose(); }
        finally { client.Dispose(); }
    }
}

internal static class SshConnection
{
    public static async Task<T> ConnectAsync<T>(Profile profile, string secret, Func<string, string, bool> trust,
        Func<string, string?> prompt, Func<ConnectionInfo, T> createClient, CancellationToken cancellation) where T : BaseClient
    {
        using var key = profile.Authentication == SshAuthentication.PrivateKey
            ? string.IsNullOrEmpty(secret) ? new PrivateKeyFile(profile.KeyPath) : new PrivateKeyFile(profile.KeyPath, secret)
            : null;
        using var keyboard = new KeyboardInteractiveAuthenticationMethod(profile.Username);
        keyboard.AuthenticationPrompt += (_, args) =>
        {
            foreach (var question in args.Prompts)
                question.Response = prompt(question.Request) ?? throw new OperationCanceledException();
        };
        using var password = new PasswordAuthenticationMethod(profile.Username, secret);
        AuthenticationMethod method = profile.Authentication switch
        {
            SshAuthentication.PrivateKey => new PrivateKeyAuthenticationMethod(profile.Username, key!),
            SshAuthentication.KeyboardInteractive => keyboard,
            _ => password
        };
        using var privateKeyMethod = method as PrivateKeyAuthenticationMethod;
        var info = new ConnectionInfo(profile.Host, profile.Port, profile.Username, method)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        var client = createClient(info);
        client.KeepAliveInterval = TimeSpan.FromSeconds(25);
        client.HostKeyReceived += (_, args) => args.CanTrust = !cancellation.IsCancellationRequested
            && trust(args.HostKeyName, args.FingerPrintSHA256);
        try
        {
            await client.ConnectAsync(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return client;
        }
        catch { client.Dispose(); throw; }
    }

}
