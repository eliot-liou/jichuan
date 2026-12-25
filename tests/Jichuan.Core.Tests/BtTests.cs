using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Jichuan.Core.Bt;
using Jichuan.Core.Http;

namespace Jichuan.Core.Tests;

/// <summary>BT 引擎本地回环测试：Bencode / 磁力 / 位图 / 分片存储 / 种子下载 / 磁力下载。</summary>
public static class BtTests
{
    public static async Task<(int Passed, int Failed)> RunAllAsync(string root)
    {
        int passed = 0, failed = 0;
        void Check(string name, bool cond, string? detail = null)
        {
            if (cond) { passed++; Console.WriteLine($"PASS  {name}"); }
            else { failed++; Console.WriteLine($"FAIL  {name}  {detail}"); }
        }

        // ── 1. Bencode 往返 ──
        var obj = new Dictionary<string, object>
        {
            ["a"] = 1L,
            ["b"] = Encoding.ASCII.GetBytes("xy"),
            ["c"] = new List<object>
            {
                2L,
                new Dictionary<string, object> { ["d"] = Encoding.ASCII.GetBytes("z") }
            }
        };
        var enc = Bencode.Encode(obj);
        var dec = (Dictionary<string, object>)Bencode.Decode(enc, out int consumed);
        Check("bencode 编解码往返一致", consumed == enc.Length && Bencode.Encode(dec).SequenceEqual(enc));

        // ── 2. 磁力 base32 / hex 解析 ──
        var h = new byte[20];
        for (int i = 0; i < 20; i++) h[i] = (byte)i;
        var b32 = TorrentInfo.Base32Encode(h);
        var (ph1, _, _) = TorrentInfo.ParseMagnet($"magnet:?xt=urn:btih:{b32}&dn=x");
        Check("磁力 base32 哈希解析", ph1.SequenceEqual(h));
        var hex = TorrentInfo.Hex(h);
        var (ph2, _, _) = TorrentInfo.ParseMagnet($"magnet:?xt=urn:btih:{hex}");
        Check("磁力 hex 哈希解析", ph2.SequenceEqual(h));

        // ── 3. 位图 ──
        var bf = new BitField(10);
        bf[3] = true;
        bf[9] = true;
        var rt = BitField.FromBytes(bf.ToBytes(), 10);
        Check("位图置位与序列化往返", rt[3] && rt[9] && !rt[0] && rt.HaveCount == 2);

        // ── 4. 分片存储校验 ──
        {
            var (_, info3, d3, _) = MakeTorrent(512 * 1024, 256 * 1024, "store.bin");
            var t3 = TorrentInfo.FromRawInfo(info3);
            using var store = PieceStore.Create(t3, Path.Combine(root, "piece-store"));
            store.WriteVerifiedPiece(0, d3.AsSpan(0, 256 * 1024).ToArray());
            bool threw = false;
            try { store.WriteVerifiedPiece(1, new byte[256 * 1024]); }
            catch (InvalidDataException) { threw = true; }
            Check("分片 SHA-1 校验拒绝坏数据", threw);
            Check("写后读回一致", store.ReadPiece(0).SequenceEqual(d3.AsSpan(0, 256 * 1024).ToArray()));
        }

        // ── 5. 种子下载（本地 peer 供种） ──
        {
            var (torrent, info, data, infoHash) = MakeTorrent(2 * 1024 * 1024, 256 * 1024, "bt-test.bin");
            var torrentPath = Path.Combine(root, "test.torrent");
            await File.WriteAllBytesAsync(torrentPath, torrent);

            using var server = new MiniBtPeer(data, infoHash, 256 * 1024, metadata: info);
            await using var engine = new BtEngine(new BtOptions { PipelineDepth = 6 });
            engine.LoadTorrent(await File.ReadAllBytesAsync(torrentPath));
            engine.AddPeer("127.0.0.1", server.Port);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var dlDir = Path.Combine(root, "bt-dl");
            var state = await engine.RunAsync(dlDir, null, cts.Token);
            Check("BT 种子下载完成", state == BtState.Completed, $"{state}: {engine.Error}");

            var file = Path.Combine(dlDir, "bt-test.bin");
            Check("BT 文件存在", File.Exists(file));
            if (File.Exists(file))
            {
                var actual = await SHA256File(file);
                Check("BT 文件 SHA-256 与源一致", actual.SequenceEqual(SHA256.HashData(data)));
            }
            Check("BT 分片位图全满（8 片）",
                engine.Store != null && engine.Store.Have.Complete && engine.Store.PieceCount == 8,
                $"have={engine.Store?.Have.HaveCount}/{engine.Store?.PieceCount}");
        }

        // ── 6. 磁力下载（ut_metadata 元数据交换） ──
        {
            var (_, info2, data2, hash2) = MakeTorrent(1536 * 1024, 256 * 1024, "magnet-test.bin");
            using var server2 = new MiniBtPeer(data2, hash2, 256 * 1024, metadata: info2);
            var magnet = $"magnet:?xt=urn:btih:{TorrentInfo.Hex(hash2)}&dn=magnet-test.bin";
            await using var engine2 = new BtEngine(new BtOptions { PipelineDepth = 6 });
            engine2.LoadMagnet(magnet);
            engine2.AddPeer("127.0.0.1", server2.Port);

            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var magDir = Path.Combine(root, "bt-magnet");
            var state2 = await engine2.RunAsync(magDir, null, cts2.Token);
            Check("磁力下载完成（元数据交换成功）", state2 == BtState.Completed,
                $"{state2}: {engine2.Error} · log={string.Join(" | ", engine2.DebugLog)}");
            var file2 = Path.Combine(magDir, "magnet-test.bin");
            Check("磁力文件 SHA-256 与源一致",
                File.Exists(file2) && (await SHA256File(file2)).SequenceEqual(SHA256.HashData(data2)));
        }

        // ── 6.5 做种上传：对端从本端拉取分片 ──
        {
            var seedData = MakeData(512 * 1024);
            var (seedTorrent, seedInfo, _, seedHash) = MakeTorrentEx(seedData, 256 * 1024, "seed-test.bin", "x");
            using var seedServer = new MiniBtPeer(seedData, seedHash, 256 * 1024, metadata: seedInfo, requestPieceOnUnchoke: 0);
            await using var seeder = new BtEngine(new BtOptions { PipelineDepth = 6, EnableDht = false });
            seeder.LoadTorrent(seedTorrent);
            seeder.AddPeer("127.0.0.1", seedServer.Port);
            using var seedCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await seeder.RunAsync(Path.Combine(root, "bt-seed"), null, seedCts.Token);

            var sw = Stopwatch.StartNew();
            while (!seedServer.PieceReceivedOk && sw.Elapsed.TotalSeconds < 10)
                await Task.Delay(50);
            Check("BT 做种上传：对端拉取分片成功", seedServer.PieceReceivedOk);
        }

        // ── 7. HTTP tracker 自动发现 peer ──
        {
            var data = MakeData(1024 * 1024);
            var (_, info, _, hash) = MakeTorrentEx(data, 256 * 1024, "tracker-http.bin", "http://placeholder/announce");
            using var server = new MiniBtPeer(data, hash, 256 * 1024, metadata: info);
            using var tracker = new MiniHttpTracker(server.Port);
            var torrent = MakeTorrentEx(data, 256 * 1024, "tracker-http.bin", $"http://127.0.0.1:{tracker.Port}/announce").Torrent;

            // 先单独验证 announce 本身
            try
            {
                var announce = await TrackerClient.AnnounceHttpAsync(
                    Probe.CreateHttpClient(), $"http://127.0.0.1:{tracker.Port}/announce",
                    hash, new byte[20], 51413, 0, 0, data.Length, CancellationToken.None, null);
                Check("HTTP tracker announce 返回 peer", announce.Peers.Count == 1 && announce.Peers[0].Port == server.Port,
                    $"peers={announce.Peers.Count}");
            }
            catch (Exception ex)
            {
                Check("HTTP tracker announce 返回 peer", false, ex.Message);
            }

            await using var engine = new BtEngine(new BtOptions { PipelineDepth = 6, EnableDht = false });
            engine.LoadTorrent(torrent);
            // 不手动 AddPeer，完全依赖 tracker 发现
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var dlDir = Path.Combine(root, "bt-tracker-http");
            var state = await engine.RunAsync(dlDir, null, cts.Token);
            Check("HTTP tracker 发现 peer 并完成下载", state == BtState.Completed,
                $"{state}: {engine.Error} · log={string.Join(" | ", engine.DebugLog)}");
            var file = Path.Combine(dlDir, "tracker-http.bin");
            Check("HTTP tracker 下载文件哈希一致",
                File.Exists(file) && (await SHA256File(file)).SequenceEqual(SHA256.HashData(data)));
        }

        // ── 8. UDP tracker 自动发现 peer ──
        {
            var bytes2 = MakeData(1024 * 1024);
            var hash3 = SHA1.HashData(MakeTorrentEx(bytes2, 256 * 1024, "tracker-udp.bin", "x").Info);
            using var server = new MiniBtPeer(bytes2, hash3, 256 * 1024, metadata: null);
            using var udpTracker = new MiniUdpTracker(server.Port);

            try
            {
                var announce2 = await TrackerUdp.AnnounceAsync("127.0.0.1", udpTracker.Port, hash3,
                    new byte[20], 51413, 0, bytes2.Length, 0, CancellationToken.None);
                Check("UDP tracker announce 返回 peer",
                    announce2.Peers.Count == 1 && announce2.Peers[0].Port == server.Port,
                    $"peers={announce2.Peers.Count}");
            }
            catch (Exception ex)
            {
                Check("UDP tracker announce 返回 peer", false, ex.Message);
            }

            var t8 = MakeTorrentEx(bytes2, 256 * 1024, "tracker-udp.bin", $"udp://127.0.0.1:{udpTracker.Port}/announce");
            await using var engine2 = new BtEngine(new BtOptions { PipelineDepth = 6, EnableDht = false });
            engine2.LoadTorrent(t8.Torrent);
            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var dlDir2 = Path.Combine(root, "bt-tracker-udp");
            var state2 = await engine2.RunAsync(dlDir2, null, cts2.Token);
            Check("UDP tracker 发现 peer 并完成下载", state2 == BtState.Completed, $"{state2}: {engine2.Error}");
        }

        // ── 9. DHT 自动发现 peer（磁力无 tracker） ──
        {
            var data = MakeData(1536 * 1024);
            var (_, info3, _, hash4) = MakeTorrentEx(data, 256 * 1024, "dht-test.bin", "x");
            using var server3 = new MiniBtPeer(data, hash4, 256 * 1024, metadata: info3);
            using var dhtNode = new MiniDhtNode(server3.Port);
            var magnet = $"magnet:?xt=urn:btih:{TorrentInfo.Hex(hash4)}&dn=dht-test.bin";
            await using var engine3 = new BtEngine(new BtOptions
            {
                PipelineDepth = 6,
                EnableDht = true,
                DhtBootstrap = new[] { $"127.0.0.1:{dhtNode.Port}" },
                PeerDiscoveryBudget = TimeSpan.FromSeconds(10)
            });
            engine3.LoadMagnet(magnet);
            using var cts3 = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var dlDir3 = Path.Combine(root, "bt-dht");
            var state3 = await engine3.RunAsync(dlDir3, null, cts3.Token);
            Check("DHT 发现 peer 并完成磁力下载", state3 == BtState.Completed, $"{state3}: {engine3.Error}");
            var file3 = Path.Combine(dlDir3, "dht-test.bin");
            Check("DHT 下载文件哈希一致",
                File.Exists(file3) && (await SHA256File(file3)).SequenceEqual(SHA256.HashData(data)));
        }

        // ── 10. PercentEncode ──
        Check("tracker info_hash 百分号编码",
            TrackerClient.PercentEncode(new byte[] { 0x00, 0xAB, 0x7E }) == "%00%AB~");

        return (passed, failed);
    }

    internal static (byte[] Torrent, byte[] Info, byte[] Data, byte[] InfoHash) MakeTorrent(
        int size, int pieceLen, string name)
        => MakeTorrentEx(MakeData(size), pieceLen, name, "http://tracker.invalid/announce");

    internal static (byte[] Torrent, byte[] Info, byte[] Data, byte[] InfoHash) MakeTorrentEx(
        byte[] data, int pieceLen, string name, string announce)
    {
        var hashes = new List<byte>();
        for (int off = 0; off < data.Length; off += pieceLen)
            hashes.AddRange(SHA1.HashData(data.AsSpan(off, Math.Min(pieceLen, data.Length - off))));

        var info = new Dictionary<string, object>
        {
            ["name"] = name,
            ["length"] = (long)data.Length,
            ["piece length"] = (long)pieceLen,
            ["pieces"] = hashes.ToArray()
        };
        var rootDict = new Dictionary<string, object>
        {
            ["info"] = info,
            ["announce"] = Encoding.UTF8.GetBytes(announce)
        };
        var torrent = Bencode.Encode(rootDict);
        var infoBytes = Bencode.Encode(info);
        return (torrent, infoBytes, data, SHA1.HashData(infoBytes));
    }

    internal static byte[] MakeData(int size)
    {
        var d = new byte[size];
        for (int i = 0; i < size; i++) d[i] = (byte)(i * 31 + 7);
        return d;
    }

    internal static async Task<byte[]> SHA256File(string path)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sha = SHA256.Create();
        return await sha.ComputeHashAsync(fs);
    }

    /// <summary>最小 BT peer：供种（bitfield + request→piece）与 ut_metadata 元数据服务。</summary>
    internal sealed class MiniBtPeer : IDisposable
    {
        private static readonly byte[] PeerId = Encoding.ASCII.GetBytes("-JT0001-abcdefghijkl");
        private readonly TcpListener _listener;
        private readonly byte[] _data;
        private readonly byte[] _infoHash;
        private readonly int _pieceLen;
        private readonly byte[]? _metadata;
        private readonly int? _requestPieceOnUnchoke;
        private bool _requested;

        public int Port { get; }

        /// <summary>对端（被测客户端）是否成功返回了被请求的分片数据。</summary>
        public bool PieceReceivedOk { get; private set; }

        public MiniBtPeer(byte[] data, byte[] infoHash, int pieceLen, byte[]? metadata,
            int? requestPieceOnUnchoke = null)
        {
            _data = data;
            _infoHash = infoHash;
            _pieceLen = pieceLen;
            _metadata = metadata;
            _requestPieceOnUnchoke = requestPieceOnUnchoke;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = LoopAsync();
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                try
                {
                    var c = await _listener.AcceptTcpClientAsync();
                    _ = HandleAsync(c);
                }
                catch
                {
                    return;
                }
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                await using (var ns = client.GetStream())
                {
                    var hs = new byte[68];
                    if (!await ReadExact(ns, hs)) return;
                    if (hs[0] != 19) return;
                    for (int i = 0; i < 20; i++)
                        if (hs[28 + i] != _infoHash[i]) return;

                    var resp = new byte[68];
                    resp[0] = 19;
                    Encoding.ASCII.GetBytes("BitTorrent protocol", 0, 19, resp, 1);
                    resp[5] = 0x10; // 支持扩展协议
                    _infoHash.CopyTo(resp, 28);
                    PeerId.CopyTo(resp, 48);
                    await ns.WriteAsync(resp);

                    int pieces = (_data.Length + _pieceLen - 1) / _pieceLen;
                    await SendAsync(ns, 5, BitfieldBytes(pieces));

                    while (true)
                    {
                        var (id, payload) = await ReadMessageAsync(ns);
                        if (id == null) return;
                        switch (id)
                        {
                            case 4: // have：等对端（做种方）有了分片再请求，测试上传服务
                                if (_requestPieceOnUnchoke != null && !PieceReceivedOk)
                                {
                                    int haveIdx = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(0));
                                    if (haveIdx == _requestPieceOnUnchoke.Value)
                                    {
                                        var req = new byte[12];
                                        BinaryPrimitives.WriteInt32BigEndian(req, haveIdx);
                                        BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(4), 0);
                                        BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(8), _pieceLen);
                                        await SendAsync(ns, 6, req);
                                    }
                                }
                                break;
                            case 2: // interested → unchoke
                                await SendAsync(ns, 1, Array.Empty<byte>());
                                if (_requestPieceOnUnchoke != null && !_requested)
                                {
                                    _requested = true;
                                    var req = new byte[12];
                                    BinaryPrimitives.WriteInt32BigEndian(req, _requestPieceOnUnchoke.Value);
                                    BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(4), 0);
                                    BinaryPrimitives.WriteInt32BigEndian(req.AsSpan(8), _pieceLen);
                                    await SendAsync(ns, 6, req);
                                }
                                break;
                            case 7: // 收到对端（做种方）返回的分片
                            {
                                int idx = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(0));
                                int begin = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(4));
                                var received = payload[8..];
                                int off = idx * _pieceLen + begin;
                                if (received.Length > 0 && off + received.Length <= _data.Length)
                                    PieceReceivedOk = received.SequenceEqual(_data.AsSpan(off, received.Length).ToArray());
                                break;
                            }
                            case 6: // request → piece
                            {
                                int idx = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(0));
                                int begin = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(4));
                                int length = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(8));
                                int off = idx * _pieceLen + begin;
                                int n = Math.Min(length, Math.Min(_pieceLen, _data.Length - off));
                                if (n <= 0) break;
                                var piece = new byte[8 + n];
                                BinaryPrimitives.WriteInt32BigEndian(piece, idx);
                                BinaryPrimitives.WriteInt32BigEndian(piece.AsSpan(4), begin);
                                _data.AsSpan(off, n).CopyTo(piece.AsSpan(8));
                                await SendAsync(ns, 7, piece);
                                break;
                            }
                            case 20: // extended
                            {
                                int ext = payload[0];
                                if (ext == 0)
                                {
                                    var dict = new Dictionary<string, object>
                                    {
                                        ["m"] = new Dictionary<string, object> { ["ut_metadata"] = 1L },
                                        ["metadata_size"] = (long)(_metadata?.Length ?? 0)
                                    };
                                    var body = new List<byte> { 0 };
                                    body.AddRange(Bencode.Encode(dict));
                                    await SendAsync(ns, 20, body.ToArray());
                                }
                                else if (ext == 1 && _metadata != null)
                                {
                                    var d = (Dictionary<string, object>)Bencode.Decode(payload[1..], out _);
                                    if (d.TryGetValue("piece", out var pObj) && pObj is long p && p >= 0)
                                    {
                                        int off = (int)p * 16384;
                                        if (off < _metadata.Length)
                                        {
                                            int n = Math.Min(16384, _metadata.Length - off);
                                            var dict2 = new Dictionary<string, object>
                                            {
                                                ["msg_type"] = 1L,
                                                ["piece"] = p,
                                                ["total_size"] = (long)_metadata.Length
                                            };
                                            var body = new List<byte> { 1 };
                                            body.AddRange(Bencode.Encode(dict2));
                                            body.AddRange(_metadata.AsSpan(off, n).ToArray());
                                            await SendAsync(ns, 20, body.ToArray());
                                        }
                                    }
                                }
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                // 客户端断开属正常
            }
        }

        private static byte[] BitfieldBytes(int pieces)
        {
            var b = new byte[(pieces + 7) / 8];
            for (int i = 0; i < b.Length; i++) b[i] = 0xFF;
            return b;
        }

        private static async Task SendAsync(Stream s, byte id, byte[] payload)
        {
            var frame = new byte[5 + payload.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame, 1 + payload.Length);
            frame[4] = id;
            payload.CopyTo(frame.AsSpan(5));
            await s.WriteAsync(frame);
        }

        private static async Task<(int? Id, byte[] Payload)> ReadMessageAsync(Stream s)
        {
            var lenBuf = new byte[4];
            if (!await ReadExact(s, lenBuf)) return (null, Array.Empty<byte>());
            int len = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
            if (len == 0) return (-1, Array.Empty<byte>());
            var b = new byte[len];
            if (!await ReadExact(s, b)) return (null, Array.Empty<byte>());
            return (b[0], b[1..]);
        }

        private static async Task<bool> ReadExact(Stream s, byte[] buf)
        {
            int off = 0;
            while (off < buf.Length)
            {
                int n = await s.ReadAsync(buf.AsMemory(off));
                if (n == 0) return false;
                off += n;
            }
            return true;
        }

        public void Dispose() => _listener.Stop();
    }

    // ── Mini HTTP tracker：announce 返回实体 peer 的 compact peers ──
    internal sealed class MiniHttpTracker : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly int _btPort;
        public int Port { get; }

        public MiniHttpTracker(int btPeerPort)
        {
            _btPort = btPeerPort;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = LoopAsync();
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                try
                {
                    var c = await _listener.AcceptTcpClientAsync();
                    _ = HandleAsync(c);
                }
                catch
                {
                    return;
                }
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                await using (var ns = client.GetStream())
                {
                    var line = await ReadLineAsync(ns);
                    if (line == null) return;
                    while (true)
                    {
                        var l = await ReadLineAsync(ns);
                        if (l == null || l.Length == 0) break;
                    }
                    var peers = new byte[] { 127, 0, 0, 1, (byte)(_btPort >> 8), (byte)(_btPort & 0xFF) };
                    var body = Bencode.Encode(new Dictionary<string, object>
                    {
                        ["interval"] = 1800L,
                        ["peers"] = peers
                    });
                    var head = $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    await ns.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await ns.WriteAsync(body);
                }
            }
            catch
            {
            }
        }

        private static async Task<string?> ReadLineAsync(Stream s)
        {
            var buf = new List<byte>(128);
            var one = new byte[1];
            while (true)
            {
                int r = await s.ReadAsync(one.AsMemory(0, 1));
                if (r == 0) return buf.Count == 0 ? null : Encoding.ASCII.GetString(buf.ToArray());
                if (one[0] == (byte)'\n') return Encoding.ASCII.GetString(buf.ToArray()).TrimEnd('\r');
                buf.Add(one[0]);
                if (buf.Count > 8192) return null;
            }
        }

        public void Dispose() => _listener.Stop();
    }

    // ── Mini UDP tracker（BEP-15 connect/announce） ──
    internal sealed class MiniUdpTracker : IDisposable
    {
        private readonly UdpClient _udp;
        private readonly int _btPort;
        public int Port { get; }

        public MiniUdpTracker(int btPeerPort)
        {
            _btPort = btPeerPort;
            _udp = new UdpClient(AddressFamily.InterNetwork);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
            _ = LoopAsync();
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                try
                {
                    var r = await _udp.ReceiveAsync();
                    var b = r.Buffer;
                    if (b.Length == 16)
                    {
                        var resp = new byte[16];
                        BinaryPrimitives.WriteInt32BigEndian(resp, 0); // action connect
                        BinaryPrimitives.WriteInt32BigEndian(resp.AsSpan(4),
                            BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(12)));
                        BinaryPrimitives.WriteInt64BigEndian(resp.AsSpan(8), 0x0102030405060708);
                        await _udp.SendAsync(resp, r.RemoteEndPoint);
                    }
                    else if (b.Length == 98)
                    {
                        var resp = new byte[26];
                        BinaryPrimitives.WriteInt32BigEndian(resp, 1); // action announce
                        BinaryPrimitives.WriteInt32BigEndian(resp.AsSpan(4),
                            BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(12)));
                        BinaryPrimitives.WriteInt32BigEndian(resp.AsSpan(8), 1800);
                        BinaryPrimitives.WriteInt32BigEndian(resp.AsSpan(12), 0);
                        BinaryPrimitives.WriteInt32BigEndian(resp.AsSpan(16), 1);
                        resp[20] = 127; resp[21] = 0; resp[22] = 0; resp[23] = 1;
                        resp[24] = (byte)(_btPort >> 8);
                        resp[25] = (byte)(_btPort & 0xFF);
                        await _udp.SendAsync(resp, r.RemoteEndPoint);
                    }
                }
                catch
                {
                    return;
                }
            }
        }

        public void Dispose() => _udp.Dispose();
    }

    // ── Mini DHT 节点：对 get_peers 返回实体 peer ──
    internal sealed class MiniDhtNode : IDisposable
    {
        private readonly UdpClient _udp;
        private readonly int _btPort;
        public int Port { get; }

        public MiniDhtNode(int btPeerPort)
        {
            _btPort = btPeerPort;
            _udp = new UdpClient(AddressFamily.InterNetwork);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
            _ = LoopAsync();
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                try
                {
                    var r = await _udp.ReceiveAsync();
                    var dict = (Dictionary<string, object>)Bencode.Decode(r.Buffer, out _);
                    if (!dict.TryGetValue("t", out var tObj) || tObj is not byte[] t) continue;
                    var peer = new byte[] { 127, 0, 0, 1, (byte)(_btPort >> 8), (byte)(_btPort & 0xFF) };
                    var resp = new Dictionary<string, object>
                    {
                        ["t"] = t,
                        ["y"] = "r",
                        ["r"] = new Dictionary<string, object>
                        {
                            ["id"] = new byte[20],
                            ["values"] = new List<object> { peer },
                            ["nodes"] = Array.Empty<byte>()
                        }
                    };
                    await _udp.SendAsync(Bencode.Encode(resp), r.RemoteEndPoint);
                }
                catch
                {
                    return;
                }
            }
        }

        public void Dispose() => _udp.Dispose();
    }
}
