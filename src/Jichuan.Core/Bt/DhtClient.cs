using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Jichuan.Core.Bt;

/// <summary>
/// 简化版 DHT（BEP-5 KRPC）：向 bootstrap 节点发起 get_peers 查询，
/// 收集对端返回的 peer 与更多节点，迭代到预算耗尽。不做路由表长期维护。
/// </summary>
public sealed class DhtClient : IDisposable
{
    private readonly UdpClient _udp;
    private readonly byte[] _nodeId = new byte[20];
    private readonly Dictionary<string, TaskCompletionSource<Dictionary<string, object>>> _pending = new();
    private readonly CancellationTokenSource _receiveCts = new();

    public int Port { get; }

    public DhtClient(int listenPort = 0)
    {
        _udp = new UdpClient(AddressFamily.InterNetwork);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, listenPort));
        Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        RandomNumberGenerator.Fill(_nodeId);
        _ = ReceiveLoopAsync(_receiveCts.Token);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await _udp.ReceiveAsync(ct);
                var dict = (Dictionary<string, object>)Bencode.Decode(r.Buffer, out _);
                if (dict.TryGetValue("t", out var tObj) && tObj is byte[] t)
                {
                    var key = Encoding.ASCII.GetString(t);
                    if (_pending.TryGetValue(key, out var tcs))
                    {
                        _pending.Remove(key);
                        tcs.TrySetResult(dict);
                    }
                }
            }
            catch
            {
                return;
            }
        }
    }

    /// <summary>在预算时间内用 get_peers 找种子对应的 peer。</summary>
    public async Task<List<TrackerPeer>> FindPeersAsync(
        byte[] infoHash, IEnumerable<string> bootstrap, TimeSpan budget, CancellationToken ct)
    {
        var peers = new List<TrackerPeer>();
        var seenPeers = new HashSet<string>();
        var visitedNodes = new HashSet<string>();
        var queue = new Queue<IPEndPoint>();

        foreach (var b in bootstrap)
        {
            try
            {
                var (host, port) = ParseBootstrap(b);
                var addrs = host is "127.0.0.1" or "localhost"
                    ? new[] { IPAddress.Loopback }
                    : await Dns.GetHostAddressesAsync(host, ct);
                var ip = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ip != null) queue.Enqueue(new IPEndPoint(ip, port));
            }
            catch
            {
            }
        }

        var deadline = DateTime.UtcNow + budget;
        int queries = 0;
        while (queue.Count > 0 && DateTime.UtcNow < deadline && peers.Count < 80 && queries < 64)
        {
            var ep = queue.Dequeue();
            var key = ep.ToString();
            if (!visitedNodes.Add(key)) continue;
            queries++;
            try
            {
                var resp = await QueryAsync(ep, "get_peers",
                    new Dictionary<string, object> { ["id"] = _nodeId, ["info_hash"] = infoHash },
                    TimeSpan.FromSeconds(2), ct);
                if (resp.TryGetValue("r", out var rObj) && rObj is Dictionary<string, object> r)
                {
                    if (r.TryGetValue("values", out var valuesObj) && valuesObj is List<object> values)
                    {
                        foreach (var v in values)
                        {
                            if (v is not byte[] b6 || b6.Length != 6) continue;
                            var peer = new TrackerPeer(new IPAddress(b6.AsSpan(0, 4)), (b6[4] << 8) | b6[5]);
                            if (seenPeers.Add($"{peer.Address}:{peer.Port}") && peer.Port > 0)
                                peers.Add(peer);
                        }
                    }
                    if (r.TryGetValue("nodes", out var nodesObj) && nodesObj is byte[] nodesRaw)
                    {
                        for (int i = 0; i + 26 <= nodesRaw.Length; i += 26)
                        {
                            var ip = new IPAddress(nodesRaw.AsSpan(i + 20, 4));
                            int port = (nodesRaw[i + 24] << 8) | nodesRaw[i + 25];
                            if (port > 0) queue.Enqueue(new IPEndPoint(ip, port));
                        }
                    }
                }
            }
            catch
            {
                // 节点无响应，跳过
            }
        }
        return peers;
    }

    private async Task<Dictionary<string, object>> QueryAsync(
        IPEndPoint ep, string method, Dictionary<string, object> args, TimeSpan timeout, CancellationToken ct)
    {
        var tx = Guid.NewGuid().ToString("N")[..8];
        var msg = new Dictionary<string, object>
        {
            ["t"] = Encoding.ASCII.GetBytes(tx),
            ["y"] = "q",
            ["q"] = method,
            ["a"] = args
        };
        var bytes = Bencode.Encode(msg);
        var tcs = new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) _pending[tx] = tcs;
        try
        {
            await _udp.SendAsync(bytes, ep, ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var reg = cts.Token.Register(() => tcs.TrySetCanceled());
            return await tcs.Task;
        }
        finally
        {
            lock (_pending) _pending.Remove(tx);
        }
    }

    private static (string Host, int Port) ParseBootstrap(string s)
    {
        int colon = s.LastIndexOf(':');
        if (colon <= 0) throw new FormatException($"无效 DHT bootstrap 地址: {s}");
        return (s[..colon], int.Parse(s[(colon + 1)..]));
    }

    public void Dispose()
    {
        _receiveCts.Cancel();
        _udp.Dispose();
        _receiveCts.Dispose();
    }
}
