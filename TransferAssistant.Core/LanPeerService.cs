using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TransferAssistant.Core;

public sealed class LanPeerService : IDisposable
{
    private const int DiscoveryPort = 5078;
    private readonly string _deviceId;
    private readonly string _digest;
    private readonly string _room;
    private readonly UdpClient _udp;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, Peer> _peers = new();
    private readonly ConcurrentDictionary<Guid, string> _sharedFiles = new();
    public event Action<Guid, TransferProgress>? SendProgress;

    public bool HasPeers => _peers.Any(pair => DateTimeOffset.UtcNow - pair.Value.SeenAt < TimeSpan.FromSeconds(20));

    public LanPeerService(string key, string deviceId)
    {
        _deviceId = deviceId;
        _digest = TransferIdentity.KeyDigest(key);
        _room = TransferIdentity.RoomId(key);
        _udp = new UdpClient { EnableBroadcast = true };
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start();
        _ = ReceiveAnnouncementsAsync();
        _ = AnnounceAsync();
        _ = AcceptAsync();
    }

    public void Share(Guid id, string path) => _sharedFiles[id] = path;

    public bool CanReach(string deviceId) => _peers.TryGetValue(deviceId, out var peer) &&
        DateTimeOffset.UtcNow - peer.SeenAt < TimeSpan.FromSeconds(20);

    public async Task DownloadAsync(string deviceId, Guid id, string targetPath, string? expectedSha256, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!_peers.TryGetValue(deviceId, out var peer) || !CanReach(deviceId))
            throw new IOException("发送设备当前不在局域网内");
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(peer.Address, peer.Port, cancellationToken);
        await using var network = tcp.GetStream();
        await network.WriteAsync(Encoding.ASCII.GetBytes(_digest), cancellationToken);
        await network.WriteAsync(id.ToByteArray(), cancellationToken);
        var lengthBytes = new byte[8];
        await network.ReadExactlyAsync(lengthBytes, cancellationToken);
        var length = BitConverter.ToInt64(lengthBytes);
        if (length < 0) throw new FileNotFoundException("发送设备已不再共享此文件");
        var temporaryPath = targetPath + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
        progress?.Report(new TransferProgress(0, length));
        await using var output = File.Create(temporaryPath);
        var buffer = new byte[65536];
        long received = 0;
        while (received < length)
        {
            var count = await network.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - received)), cancellationToken);
            if (count == 0) throw new EndOfStreamException("直连传输中断");
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            received += count;
            if (length > 0) progress?.Report(new TransferProgress(received, length));
        }
        await output.FlushAsync(cancellationToken);
        output.Close();
        if (expectedSha256 is not null)
        {
            await using var verify = File.OpenRead(temporaryPath);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(verify, cancellationToken));
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("文件校验失败");
        }
        File.Move(temporaryPath, targetPath, true);
        }
        finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
    }

    private async Task AnnounceAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes($"{_room}|{_deviceId}|{((IPEndPoint)_listener.LocalEndpoint).Port}");
                await _udp.SendAsync(bytes, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort), _stop.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { }
            try { await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReceiveAnnouncementsAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var received = await _udp.ReceiveAsync(_stop.Token);
                var parts = Encoding.UTF8.GetString(received.Buffer).Split('|');
                if (parts.Length != 3 || parts[0] != _room || parts[1] == _deviceId ||
                    !int.TryParse(parts[2], out var port) || port is < 1 or > 65535) continue;
                _peers[parts[1]] = new Peer(received.RemoteEndPoint.Address, port, DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { }
        }
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = ServeAsync(tcp);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
        }
    }

    private async Task ServeAsync(TcpClient tcp)
    {
        using (tcp)
        {
            try
            {
                await using var network = tcp.GetStream();
                var digestBytes = new byte[64];
                var idBytes = new byte[16];
                await network.ReadExactlyAsync(digestBytes, _stop.Token);
                await network.ReadExactlyAsync(idBytes, _stop.Token);
                var valid = CryptographicOperations.FixedTimeEquals(digestBytes, Encoding.ASCII.GetBytes(_digest));
                var id = new Guid(idBytes);
                if (!valid || !_sharedFiles.TryGetValue(id, out var path) || !File.Exists(path))
                {
                    await network.WriteAsync(BitConverter.GetBytes(-1L), _stop.Token);
                    return;
                }
                await using var input = File.OpenRead(path);
                await network.WriteAsync(BitConverter.GetBytes(input.Length), _stop.Token);
                var buffer = new byte[65536];
                long sent = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, _stop.Token)) != 0)
                {
                    await network.WriteAsync(buffer.AsMemory(0, count), _stop.Token);
                    sent += count;
                    if (input.Length > 0) SendProgress?.Invoke(id, new TransferProgress(sent, input.Length));
                }
            }
            catch (Exception) { /* A disconnected recipient does not stop the peer listener. */ }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _udp.Dispose();
        _listener.Stop();
        _stop.Dispose();
    }

    private sealed record Peer(IPAddress Address, int Port, DateTimeOffset SeenAt);
}
