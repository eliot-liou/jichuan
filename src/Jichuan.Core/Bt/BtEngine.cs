using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using Jichuan.Core.Common;
using Jichuan.Core.Http;

namespace Jichuan.Core.Bt;

public enum BtState
{
    Idle,
    Metadata,
    Downloading,
    Seeding,
    Paused,
    Completed,
    Error
}

public sealed class BtOptions
{
    public int MaxPeers { get; init; } = 30;
    public int PipelineDepth { get; init; } = 8;
    public int ListenPort { get; init; } = 51413;
    /// <summary>是否启用 DHT 找 peer。</summary>
    public bool EnableDht { get; init; } = true;
    /// <summary>DHT bootstrap 节点，host:port。</summary>
    public IReadOnlyList<string> DhtBootstrap { get; init; } = new[]
    {
        "router.bittorrent.com:6881",
        "dht.transmissionbt.com:6881",
        "router.utorrent.com:6881"
    };
    /// <summary>DHT 查询预算。</summary>
    public TimeSpan PeerDiscoveryBudget { get; init; } = TimeSpan.FromSeconds(20);
}

public sealed class BtProgress
{
    public long Downloaded { get; init; }
    public long Total { get; init; }
    public double SpeedBps { get; init; }
    public int Peers { get; init; }
    public int PiecesDone { get; init; }
    public int PiecesTotal { get; init; }
    public BtState State { get; init; }
    public string? Error { get; init; }
    public double Percent => Total > 0 ? Math.Min(100.0, Downloaded * 100.0 / Total) : 0;
}

/// <summary>
/// BT 下载引擎：
/// - 种子 / 磁力（ut_metadata 元数据交换）两种入口
/// - 顺序分片调度 + 多 peer 流水线请求 + SHA-1 分片校验
/// - 已下载分片向对端广播 Have
/// </summary>
public sealed class BtEngine : IAsyncDisposable
{
    private sealed class PieceAssembly
    {
        public required byte[] Data { get; init; }
        public required bool[] Got { get; init; }
        public required int BlockCount { get; init; }
        public int GotCount { get; set; }
    }

    private sealed class PeerState
    {
        public required PeerConnection Conn { get; init; }
        public HashSet<(int, int)> Pending { get; } = new();
        public SemaphoreSlim PumpLock { get; } = new(1, 1);
    }

    private readonly BtOptions _opt;
    private readonly object _lock = new();
    private readonly Dictionary<string, PeerConnection> _peers = new();
    private readonly Dictionary<string, PeerState> _peerStates = new();
    private readonly Dictionary<int, PieceAssembly> _active = new();
    private readonly HashSet<(int Piece, int Block)> _inFlight = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SpeedMeter _meter = new();
    private readonly HashSet<string> _knownPeers = new();
    private HttpClient? _http;
    /// <summary>节点发现的调试日志（测试与排查用）。</summary>
    public List<string> DebugLog { get; } = new();

    private TorrentInfo? _torrent;
    private PieceStore? _store;
    private byte[] _peerId;
    private BtState _state = BtState.Idle;
    private string? _error;

    // 磁力元数据
    private byte[]?[] _metaPieces = Array.Empty<byte[]?>();
    private int _metaSize = -1;
    private int _metaReceived;
    private bool _metadataDone;
    private List<string> _magnetTrackers = new();

    public BtEngine(BtOptions? options = null)
    {
        _opt = options ?? new BtOptions();
        _peerId = new byte[20];
        RandomNumberGenerator.Fill(_peerId.AsSpan());
        // Azureus 风格前缀：-JC1000-
        var tag = System.Text.Encoding.ASCII.GetBytes("-JC1000-");
        tag.CopyTo(_peerId, 0);
    }

    public BtState State => _state;
    public string? Error => _error;
    public TorrentInfo? Torrent => _torrent;
    public PieceStore? Store => _store;
    public int PeerCount { get { lock (_lock) return _peers.Count; } }
    public byte[] PeerId => _peerId;

    /// <summary>加载 .torrent 文件。</summary>
    public void LoadTorrent(byte[] torrentBytes) => _torrent = TorrentInfo.Parse(torrentBytes);

    /// <summary>加载磁力链接（只拿到 info hash，元数据需向 peer 交换）。</summary>
    public void LoadMagnet(string magnet)
    {
        var (hash, name, trackers) = TorrentInfo.ParseMagnet(magnet);
        _magnetTrackers = trackers;
        _magnetHash = hash;
        _magnetName = name;
        _state = BtState.Metadata;
    }

    private byte[]? _magnetHash;
    private string? _magnetName;

    public byte[] ExpectInfoHash => _torrent?.InfoHash ?? _magnetHash ?? throw new InvalidOperationException("尚未加载种子或磁力");

    /// <summary>手动加 peer（也用于 tracker/DHT 发现的节点），自动去重。</summary>
    public void AddPeer(string host, int port)
    {
        lock (_lock)
        {
            if (!_knownPeers.Add($"{host}:{port}")) return;
        }
        _ = PeerLoopAsync(host, port, _stop.Token);
    }

    /// <summary>通过 tracker 与 DHT 自动发现 peer。</summary>
    private async Task DiscoverPeersAsync(CancellationToken ct)
    {
        var hash = _torrent?.InfoHash ?? _magnetHash;
        if (hash == null) return;

        var trackers = ((_torrent?.Trackers) ?? _magnetTrackers).Distinct().ToList();
        lock (DebugLog) DebugLog.Add($"trackers={trackers.Count}");
        _http ??= Probe.CreateHttpClient();
        foreach (var tr in trackers.Take(10))
        {
            try
            {
                TrackerAnnounceResult res;
                if (tr.StartsWith("udp://", StringComparison.OrdinalIgnoreCase))
                {
                    var (h, p) = TrackerClient.ParseUdpUrl(tr);
                    res = await TrackerUdp.AnnounceAsync(h, p, hash, _peerId, _opt.ListenPort,
                        0, _torrent?.TotalLength ?? -1, 0, ct);
                }
                else if (tr.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    res = await TrackerClient.AnnounceHttpAsync(_http, tr, hash, _peerId, _opt.ListenPort,
                        0, 0, _torrent?.TotalLength ?? -1, ct);
                }
                else
                {
                    continue;
                }
                lock (DebugLog) DebugLog.Add($"{tr} -> {res.Peers.Count}"
                    + (res.FailureReason != null ? $" FAIL: {res.FailureReason}" : ""));
                foreach (var p in res.Peers)
                    AddPeer(p.Address.ToString(), p.Port);
            }
            catch (Exception ex)
            {
                lock (DebugLog) DebugLog.Add($"{tr} FAIL {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (_opt.EnableDht && _opt.DhtBootstrap.Count > 0)
        {
            try
            {
                using var dht = new DhtClient();
                var peers = await dht.FindPeersAsync(hash, _opt.DhtBootstrap, _opt.PeerDiscoveryBudget, ct);
                lock (DebugLog) DebugLog.Add($"dht -> {peers.Count}");
                foreach (var p in peers)
                    AddPeer(p.Address.ToString(), p.Port);
            }
            catch (Exception ex)
            {
                lock (DebugLog) DebugLog.Add($"dht FAIL {ex.Message}");
            }
        }
    }

    private static byte[] MakePeerId(byte[] hash, string? name)
    {
        var id = new byte[20];
        RandomNumberGenerator.Fill(id);
        return id;
    }

    private async Task SendInterestedAllAsync()
    {
        List<PeerConnection> peers;
        lock (_lock) peers = _peers.Values.ToList();
        foreach (var p in peers)
        {
            try
            {
                if (_store != null && p.PeerHave == null && p.PeerHaveRaw != null)
                    p.PeerHave = BitField.FromBytes(p.PeerHaveRaw, _store.PieceCount);
                if (!p.AmInterested) await p.SendInterestedAsync(_stop.Token);
            }
            catch { }
        }
    }

    public void SetStoreRoot(string downloadDir)
    {
        if (_torrent == null) throw new InvalidOperationException("元数据未就绪，无法创建存储");
        _store = PieceStore.Create(_torrent, downloadDir);
    }

    public async Task<BtState> RunAsync(string downloadDir, IProgress<BtProgress>? progress, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = linked.Token;
        long lastReport = 0;

        void Report(bool force = false)
        {
            if (!force)
            {
                var now = Environment.TickCount64;
                var prev = Interlocked.Read(ref lastReport);
                if (now - prev < 100) return;
                if (Interlocked.CompareExchange(ref lastReport, now, prev) != prev) return;
            }
            long downloaded = 0;
            if (_store != null)
                for (int i = 0; i < _store.PieceCount; i++)
                    if (_store.Have[i]) downloaded += _store.PieceLengthAt(i);
            progress?.Report(new BtProgress
            {
                Downloaded = downloaded,
                Total = _torrent?.TotalLength ?? 0,
                SpeedBps = _meter.Bps,
                Peers = PeerCount,
                PiecesDone = _store?.Have.HaveCount ?? 0,
                PiecesTotal = _store?.PieceCount ?? 0,
                State = _state,
                Error = _error
            });
        }

        try
        {
            // 自动发现 peer（tracker + DHT），与元数据/下载阶段并行
            _ = Task.Run(() => DiscoverPeersAsync(token), token);

            // 阶段 1：磁力 → 等待元数据
            if (_torrent == null)
            {
                _state = BtState.Metadata;
                Report(true);
                while (!_metadataDone && !token.IsCancellationRequested)
                {
                    await Task.Delay(50, token);
                }
                if (!_metadataDone)
                {
                    _state = BtState.Paused;
                    return _state;
                }
                _torrent = TorrentInfo.FromRawInfo(_metaPieces.Select(p => p!).Aggregate(new List<byte>(), (a, b) => { a.AddRange(b); return a; }).ToArray(), _magnetTrackers);
                if (_magnetHash != null && !_torrent.InfoHash.AsSpan().SequenceEqual(_magnetHash))
                {
                    _error = "元数据 info hash 校验失败";
                    _state = BtState.Error;
                    Report(true);
                    return _state;
                }
            }

            // 阶段 2：建立存储并下载
            if (_store == null) SetStoreRoot(downloadDir);
            _state = BtState.Downloading;
            await SendInterestedAllAsync();
            await KickAllPeersAsync();
            Report(true);

            while (!token.IsCancellationRequested && !_store!.Have.Complete)
            {
                await Task.Delay(100, token);
                Report(false);
            }

            if (token.IsCancellationRequested)
            {
                _state = BtState.Paused;
            }
            else
            {
                _state = BtState.Completed;
            }
            Report(true);
            return _state;
        }
        catch (OperationCanceledException)
        {
            _state = BtState.Paused;
            return _state;
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            _state = BtState.Error;
            Report(true);
            return _state;
        }
    }

    private async Task PeerLoopAsync(string host, int port, CancellationToken ct)
    {
        var infoHash = ExpectInfoHash;
        PeerConnection? pc = null;
        PeerState? state = null;
        try
        {
            pc = await PeerConnection.ConnectAsync(host, port, infoHash, _peerId, ct);
            state = new PeerState { Conn = pc };
            lock (_lock)
            {
                _peers[pc.Endpoint] = pc;
                _peerStates[pc.Endpoint] = state;
            }
            lock (DebugLog) DebugLog.Add($"peer {pc.Endpoint} connected");
            await pc.SendExtendedHandshakeAsync(0, ct);

            if (_store != null)
            {
                await pc.SendBitfieldAsync(_store.Have, ct);
            }
            // interested 与存储无关：连接后立即发送，避免与「批量补发」的时序竞态
            if (!pc.AmInterested) await pc.SendInterestedAsync(ct);

            while (!ct.IsCancellationRequested)
            {
                var msg = await pc.ReadMessageAsync(ct);
                if (msg == null) break;
                switch (msg.Id)
                {
                    case 0:
                        pc.PeerChoked = true;
                        break;
                    case 1:
                        pc.PeerChoked = false;
                        await PumpStateAsync(state, ct);
                        break;
                    case 4:
                        if (pc.PeerHave != null) pc.PeerHave[msg.Index] = true;
                        break;
                    case 5:
                        pc.PeerHaveRaw = msg.Data;
                        if (_store != null)
                            pc.PeerHave = BitField.FromBytes(msg.Data!, _store.PieceCount);
                        break;
                    case 7:
                        state.Pending.Remove((msg.Index, msg.Begin));
                        OnBlock(msg.Index, msg.Begin, msg.Data!);
                        await PumpStateAsync(state, ct);
                        break;
                    case 6:
                        // 对端请求分片：作为做种方提供服务
                        if (_store != null && msg.Index >= 0 && msg.Index < _store.PieceCount
                            && _store.Have[msg.Index])
                        {
                            try
                            {
                                var pieceData = _store.ReadPiece(msg.Index);
                                int len = Math.Min(msg.Length, pieceData.Length - msg.Begin);
                                if (len > 0)
                                {
                                    var slice = new byte[len];
                                    Array.Copy(pieceData, msg.Begin, slice, 0, len);
                                    await pc.SendPieceAsync(msg.Index, msg.Begin, slice, ct);
                                    lock (DebugLog) DebugLog.Add($"served piece {msg.Index}+{msg.Begin} to {pc.Endpoint}");
                                }
                            }
                            catch
                            {
                            }
                        }
                        break;
                    case 20:
                        await OnExtendedAsync(pc, msg, ct);
                        break;
                }
                if (_store != null && !pc.PeerChoked)
                    await PumpStateAsync(state, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            lock (DebugLog) DebugLog.Add($"peer {host}:{port} FAIL {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lock (DebugLog) DebugLog.Add($"peer {host}:{port} closed");
            if (state != null)
            {
                foreach (var (p, b) in state.Pending)
                    lock (_lock) _inFlight.Remove((p, b));
            }
            if (pc != null)
            {
                lock (_lock)
                {
                    _peers.Remove(pc.Endpoint);
                    _peerStates.Remove(pc.Endpoint);
                }
                pc.Dispose();
            }
        }
    }

    private async Task PumpStateAsync(PeerState state, CancellationToken ct)
    {
        if (_store == null || state.Conn.PeerChoked) return;
        await state.PumpLock.WaitAsync(ct);
        try
        {
            await PumpAsync(state.Conn, state.Pending, ct);
        }
        finally
        {
            state.PumpLock.Release();
        }
    }

    /// <summary>存储就绪后踢所有 peer 一把（磁力场景：peer 可能在 store 就绪前就已 unchoke）。</summary>
    private async Task KickAllPeersAsync()
    {
        List<PeerState> states;
        lock (_lock) states = _peerStates.Values.ToList();
        foreach (var s in states)
        {
            if (!s.Conn.PeerChoked)
            {
                try { await PumpStateAsync(s, _stop.Token); } catch { }
            }
        }
    }

    private async Task PumpAsync(PeerConnection pc, HashSet<(int, int)> pending, CancellationToken ct)
    {
        while (!pc.PeerChoked && _store != null && pending.Count < _opt.PipelineDepth)
        {
            if (!TryPickBlock(pc, pending, out int piece, out int begin, out int len)) break;
            pending.Add((piece, begin));
            try
            {
                await pc.SendRequestAsync(piece, begin, len, ct);
            }
            catch
            {
                lock (_lock) _inFlight.Remove((piece, begin / PeerConnection.BlockSize));
                throw;
            }
        }
    }

    private bool TryPickBlock(PeerConnection pc, HashSet<(int, int)> pending,
        out int pieceIndex, out int begin, out int len)
    {
        pieceIndex = -1;
        begin = 0;
        len = 0;
        if (_store == null) return false;
        if (pc.PeerHave == null && pc.PeerHaveRaw != null)
            pc.PeerHave = BitField.FromBytes(pc.PeerHaveRaw, _store.PieceCount);
        if (pc.PeerHave == null) return false;

        lock (_lock)
        {
            for (int p = 0; p < _store.PieceCount; p++)
            {
                if (_store.Have[p]) continue;
                if (!pc.PeerHave[p]) continue;
                if (!_active.TryGetValue(p, out var asm))
                {
                    if (_active.Count >= _opt.MaxPeers * 2) continue; // 满则找下一个
                    int pieceLen = _store.PieceLengthAt(p);
                    int blocks = (pieceLen + PeerConnection.BlockSize - 1) / PeerConnection.BlockSize;
                    asm = new PieceAssembly
                    {
                        Data = new byte[pieceLen],
                        Got = new bool[blocks],
                        BlockCount = blocks
                    };
                    _active[p] = asm;
                }
                for (int b = 0; b < asm.BlockCount; b++)
                {
                    if (asm.Got[b]) continue;
                    if (_inFlight.Contains((p, b))) continue;
                    _inFlight.Add((p, b));
                    pieceIndex = p;
                    begin = b * PeerConnection.BlockSize;
                    len = Math.Min(PeerConnection.BlockSize, asm.Data.Length - begin);
                    return true;
                }
            }
        }
        return false;
    }

    private void OnBlock(int piece, int begin, byte[] data)
    {
        PieceAssembly? done = null;
        int donePiece = -1;
        byte[]? doneData = null;

        lock (_lock)
        {
            if (_store == null || piece >= _store.PieceCount || _store.Have[piece]) return;
            if (!_active.TryGetValue(piece, out var asm)) return;
            int blockIdx = begin / PeerConnection.BlockSize;
            if (blockIdx < 0 || blockIdx >= asm.BlockCount || asm.Got[blockIdx]) return;
            int n = Math.Min(data.Length, asm.Data.Length - begin);
            Array.Copy(data, 0, asm.Data, begin, n);
            asm.Got[blockIdx] = true;
            asm.GotCount++;
            _inFlight.Remove((piece, blockIdx));
            if (asm.GotCount >= asm.BlockCount)
            {
                _active.Remove(piece);
                done = asm;
                donePiece = piece;
                doneData = asm.Data;
            }
        }

        if (done != null && doneData != null)
        {
            try
            {
                _store!.WriteVerifiedPiece(donePiece, doneData);
                _meter.Add(doneData.Length);
            }
            catch (InvalidDataException)
            {
                // 分片校验失败：丢弃重试
            }
            _ = BroadcastHaveAsync(donePiece);
        }
    }

    private async Task BroadcastHaveAsync(int piece)
    {
        List<PeerConnection> peers;
        lock (_lock) peers = _peers.Values.ToList();
        foreach (var p in peers)
        {
            try { await p.SendHaveAsync(piece, _stop.Token); }
            catch { }
        }
    }

    private async Task OnExtendedAsync(PeerConnection pc, PeerMessage msg, CancellationToken ct)
    {
        if (msg.ExtId == 0 && msg.Data != null)
        {
            // 对端扩展握手
            var dict = (Dictionary<string, object>)Bencode.Decode(msg.Data, out _);
            if (dict.TryGetValue("metadata_size", out var ms) && ms is long ml && ml > 0)
            {
                pc.SetMetadataSize((int)ml);
                lock (DebugLog) DebugLog.Add($"ext handshake metadata_size={ml}");
                if (_torrent == null) RequestMetadata((int)ml, ct);
            }
        }
        else if (msg.ExtId == 1 && msg.Data != null)
        {
            // ut_metadata 消息
            var dict = (Dictionary<string, object>)Bencode.Decode(msg.Data, out int consumed);
            if (dict.TryGetValue("msg_type", out var mt) && mt is long type)
            {
                if (type == 1 && dict.TryGetValue("piece", out var pObj) && pObj is long piece)
                {
                    int total = dict.TryGetValue("total_size", out var ts) && ts is long tss ? (int)tss : _metaSize;
                    var payload = msg.Data.AsSpan(consumed).ToArray();
                    OnMetadataPiece((int)piece, total, payload);
                }
            }
        }
    }

    private void RequestMetadata(int size, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_metaSize > 0 || size <= 0) return;
            _metaSize = size;
            _metaPieces = new byte[]?[(size + 16384 - 1) / 16384];
            lock (DebugLog) DebugLog.Add($"request metadata pieces={_metaPieces.Length}");
        }
        List<PeerConnection> peers;
        lock (_lock) peers = _peers.Values.ToList();
        foreach (var pc in peers)
        {
            for (int i = 0; i < _metaPieces.Length; i++)
            {
                try { _ = pc.SendMetadataRequestAsync(i, ct); } catch { }
            }
        }
    }

    private void OnMetadataPiece(int piece, int total, byte[] data)
    {
        bool nowDone = false;
        lock (_lock)
        {
            if (_metadataDone || piece < 0 || piece >= _metaPieces.Length) return;
            if (_metaPieces[piece] != null) return;
            _metaPieces[piece] = data;
            _metaReceived++;
            lock (DebugLog) DebugLog.Add($"metadata piece {piece} received ({_metaReceived}/{_metaPieces.Length})");
            if (_metaPieces.All(p => p != null))
            {
                _metadataDone = true;
                nowDone = true;
            }
        }
        if (nowDone)
        {
            lock (DebugLog) DebugLog.Add("metadata complete");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        List<PeerConnection> peers;
        lock (_lock) peers = _peers.Values.ToList();
        foreach (var p in peers) p.Dispose();
        _store?.Dispose();
        _stop.Dispose();
        await Task.CompletedTask;
    }
}
