using MyShell.Modules.Serial;
using System.Net;
using System.Net.Sockets;
using System.IO;
using MyShell.Modules.Terminal;

namespace MyShell.Modules.Network;

internal enum NetworkMode { TcpClient, TcpServer, Udp, Serial }

internal sealed class NetworkPeer(TcpClient client)
{
    public TcpClient Client { get; } = client;
    public IPEndPoint EndPoint { get; } = (IPEndPoint)client.Client.RemoteEndPoint!;
    public override string ToString() => EndPoint.ToString();
}

internal sealed class NetworkConnection(NetworkMode mode) : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<NetworkPeer, Task> peers = new();
    private TcpClient? client;
    private TcpListener? listener;
    private UdpClient? udp;
    private SerialTransport? serial;
    private Task<SerialTransport>? openingSerial;
    private Task? serialWrite;
    private Task? receive;
    private bool disposed;
    public IPEndPoint? LocalEndPoint { get; private set; }
    public string LocalAddress { get; private set; } = "";
    public event Action<NetworkPeer, bool>? PeerChanged;
    public event Action<string, byte[]>? Received;
    public event Action<Exception?>? Ended;

    public async Task StartAsync(IPAddress local, int localPort, string host, int remotePort, Profile? serialProfile)
    {
        switch (mode)
        {
            case NetworkMode.TcpClient:
                client = new TcpClient();
                await client.ConnectAsync(host, remotePort, lifetime.Token);
                LocalEndPoint = (IPEndPoint)client.Client.LocalEndPoint!;
                break;
            case NetworkMode.TcpServer:
                listener = new TcpListener(local, localPort);
                listener.Start();
                LocalEndPoint = (IPEndPoint)listener.LocalEndpoint;
                break;
            case NetworkMode.Udp:
                udp = new UdpClient(new IPEndPoint(local, localPort));
                LocalEndPoint = (IPEndPoint)udp.Client.LocalEndPoint!;
                break;
            case NetworkMode.Serial:
                var profile = serialProfile ?? throw new ArgumentNullException(nameof(serialProfile));
                openingSerial = Task.Run(() => new SerialTransport(profile), lifetime.Token);
                serial = await openingSerial;
                LocalAddress = profile.Endpoint;
                break;
        }
        if (LocalEndPoint is not null) LocalAddress = LocalEndPoint.ToString();
    }

    public void BeginReceiving() => receive = ObserveAsync(mode switch
    {
        NetworkMode.TcpClient => ReadTcpAsync(new NetworkPeer(client!)),
        NetworkMode.TcpServer => AcceptAsync(),
        NetworkMode.Serial => ReadSerialAsync(serial!),
        _ => ReadUdpAsync()
    });

    public async Task<string> SendAsync(byte[] data, NetworkPeer? peer, string host, int port,
        CancellationToken token)
    {
        if (serial is { } portDevice)
        {
            serialWrite = Task.Run(() => portDevice.Write(data), token);
            await serialWrite;
            return LocalAddress;
        }
        if (udp is { } datagrams)
        {
            IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
                ? [literal] : await Dns.GetHostAddressesAsync(host, datagrams.Client.AddressFamily, token);
            var address = addresses.FirstOrDefault(candidate => candidate.AddressFamily == datagrams.Client.AddressFamily)
                ?? throw new ArgumentException("目标地址与 UDP 本地地址类型不匹配。");
            var endpoint = new IPEndPoint(address, port);
            await datagrams.SendAsync(data, endpoint, token);
            return endpoint.ToString();
        }

        var target = client ?? (peer is not null && peers.ContainsKey(peer) ? peer.Client : null)
            ?? throw new InvalidOperationException("请选择已连接的客户端。");
        var remote = (IPEndPoint)target.Client.RemoteEndPoint!;
        await target.GetStream().WriteAsync(data, token);
        return remote.ToString();
    }

    private async Task ObserveAsync(Task operation)
    {
        Exception? error = null;
        try { await operation; }
        catch (Exception ex) { error = ex; }
        if (!lifetime.IsCancellationRequested) Ended?.Invoke(error);
    }

    private async Task AcceptAsync()
    {
        while (!lifetime.IsCancellationRequested)
        {
            var accepted = await listener!.AcceptTcpClientAsync(lifetime.Token);
            if (lifetime.IsCancellationRequested)
            {
                accepted.Dispose();
                break;
            }
            var peer = new NetworkPeer(accepted);
            PeerChanged?.Invoke(peer, true);
            peers.Add(peer, ReadPeerAsync(peer));
        }
    }

    private async Task ReadPeerAsync(NetworkPeer peer)
    {
        await Task.Yield();
        try { await ReadTcpAsync(peer); }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            peer.Client.Dispose();
            peers.Remove(peer);
            if (!lifetime.IsCancellationRequested) PeerChanged?.Invoke(peer, false);
        }
    }

    private async Task ReadTcpAsync(NetworkPeer peer)
    {
        var buffer = new byte[8192];
        var stream = peer.Client.GetStream();
        while (!lifetime.IsCancellationRequested)
        {
            int count = await stream.ReadAsync(buffer, lifetime.Token);
            if (count == 0) break;
            Received?.Invoke(peer.EndPoint.ToString(), buffer.AsSpan(0, count).ToArray());
            await Task.Yield();
        }
    }

    private async Task ReadUdpAsync()
    {
        while (!lifetime.IsCancellationRequested)
        {
            var result = await udp!.ReceiveAsync(lifetime.Token);
            Received?.Invoke(result.RemoteEndPoint.ToString(), result.Buffer);
            await Task.Yield();
        }
    }

    private async Task ReadSerialAsync(SerialTransport device)
    {
        var buffer = new byte[8192];
        while (!lifetime.IsCancellationRequested)
        {
            int count;
            try { count = await Task.Run(() => device.Read(buffer), lifetime.Token); }
            catch (TimeoutException) { continue; }
            if (!lifetime.IsCancellationRequested && count > 0)
                Received?.Invoke(LocalAddress, buffer.AsSpan(0, count).ToArray());
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        var activePeers = peers.ToArray();
        listener?.Stop();
        client?.Dispose();
        udp?.Dispose();
        foreach (var (peer, _) in activePeers) peer.Client.Dispose();
        try
        {
            if (receive is not null) await receive;
            await Task.WhenAll(activePeers.Select(pair => pair.Value));
            if (serialWrite is not null)
            {
                try { await serialWrite; }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or OperationCanceledException) { }
            }
        }
        finally
        {
            try
            {
                if (openingSerial is not null)
                {
                    SerialTransport? device = null;
                    try { device = await openingSerial; }
                    catch (Exception) { }
                    device?.Dispose();
                }
            }
            finally { lifetime.Dispose(); }
        }
    }
}
