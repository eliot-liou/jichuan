using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Jichuan.Core.Bt;

/// <summary>UDP Tracker announce（BEP-15）。</summary>
public static class TrackerUdp
{
    private const long ProtocolId = 0x41727101980;

    public static async Task<TrackerAnnounceResult> AnnounceAsync(
        string host, int port, byte[] infoHash, byte[] peerId, int listenPort,
        long downloaded, long left, long uploaded, CancellationToken ct, int timeoutMs = 5000)
    {
        var addresses = host is "127.0.0.1" or "localhost"
            ? new[] { IPAddress.Loopback }
            : await Dns.GetHostAddressesAsync(host, ct);
        var ips = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
        if (ips.Length == 0) throw new IOException($"无法解析 tracker 域名: {host}");
        var ep = new IPEndPoint(ips[0], port);

        using var udp = new UdpClient(AddressFamily.InterNetwork);

        // 1. connect
        int tx = Random.Shared.Next(1, int.MaxValue);
        var connect = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(connect, ProtocolId);
        BinaryPrimitives.WriteInt32BigEndian(connect.AsSpan(8), 0);
        BinaryPrimitives.WriteInt32BigEndian(connect.AsSpan(12), tx);
        await udp.SendAsync(connect, ep, ct);
        var resp = await ReceiveAsync(udp, timeoutMs, ct);
        if (BinaryPrimitives.ReadInt32BigEndian(resp.AsSpan(0)) != 0 || resp.Length < 16)
            throw new IOException("UDP tracker connect 响应异常");
        if (BinaryPrimitives.ReadInt32BigEndian(resp.AsSpan(4)) != tx)
            throw new IOException("UDP tracker 事务号不匹配");
        long connId = BinaryPrimitives.ReadInt64BigEndian(resp.AsSpan(8));

        // 2. announce
        tx = Random.Shared.Next(1, int.MaxValue);
        var ann = new byte[98];
        BinaryPrimitives.WriteInt64BigEndian(ann, connId);
        BinaryPrimitives.WriteInt32BigEndian(ann.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32BigEndian(ann.AsSpan(12), tx);
        infoHash.CopyTo(ann, 16);
        peerId.CopyTo(ann, 36);
        BinaryPrimitives.WriteInt64BigEndian(ann.AsSpan(56), downloaded);
        BinaryPrimitives.WriteInt64BigEndian(ann.AsSpan(64), left);
        BinaryPrimitives.WriteInt64BigEndian(ann.AsSpan(72), uploaded);
        BinaryPrimitives.WriteInt32BigEndian(ann.AsSpan(80), 0); // event
        BinaryPrimitives.WriteInt32BigEndian(ann.AsSpan(84), 0); // ip
        BinaryPrimitives.WriteInt32BigEndian(ann.AsSpan(88), Random.Shared.Next()); // key
        BinaryPrimitives.WriteInt32BigEndian(ann.AsSpan(92), -1); // num_want
        BinaryPrimitives.WriteInt16BigEndian(ann.AsSpan(96), (short)listenPort);
        await udp.SendAsync(ann, ep, ct);
        var ar = await ReceiveAsync(udp, timeoutMs, ct);
        if (ar.Length < 20 || BinaryPrimitives.ReadInt32BigEndian(ar.AsSpan(0)) != 1)
            throw new IOException("UDP tracker announce 响应异常");
        if (BinaryPrimitives.ReadInt32BigEndian(ar.AsSpan(4)) != tx)
            throw new IOException("UDP tracker 事务号不匹配");

        int interval = BinaryPrimitives.ReadInt32BigEndian(ar.AsSpan(8));
        var peers = new List<TrackerPeer>();
        for (int i = 20; i + 6 <= ar.Length; i += 6)
            peers.Add(new TrackerPeer(new IPAddress(ar.AsSpan(i, 4)), (ar[i + 4] << 8) | ar[i + 5]));
        return new TrackerAnnounceResult(peers, interval, null);
    }
    private static async Task<byte[]> ReceiveAsync(UdpClient udp, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var r = await udp.ReceiveAsync(cts.Token);
        return r.Buffer;
    }
}
