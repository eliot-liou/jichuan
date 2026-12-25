using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Jichuan.Core.Bt;

public sealed class PeerMessage
{
    public int Id { get; init; } = -1; // -1 = 心跳
    public int Index { get; init; }
    public int Begin { get; init; }
    public int Length { get; init; }
    public byte[]? Data { get; init; }
    public int ExtId { get; init; }
}

/// <summary>BitTorrent peer wire 连接（BEP-3 基础 + BEP-10 扩展握手）。</summary>
public sealed class PeerConnection : IDisposable
{
    public const int BlockSize = 16 * 1024;

    private readonly TcpClient _client;
    private NetworkStream _stream = null!;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public string Host { get; }
    public int Port { get; }
    public string Endpoint => $"{Host}:{Port}";

    public bool PeerChoked { get; set; } = true;
    public bool AmInterested { get; private set; }
    public BitField? PeerHave { get; set; }
    public byte[]? PeerHaveRaw { get; set; }
    public bool SupportsExtensions { get; private set; }
    public int MetadataSize { get; private set; } = -1;

    private PeerConnection(string host, int port, TcpClient client)
    {
        Host = host;
        Port = port;
        _client = client;
    }

    public static async Task<PeerConnection> ConnectAsync(
        string host, int port, byte[] infoHash, byte[] peerId, CancellationToken ct)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            await client.ConnectAsync(host, port, ct);
            var pc = new PeerConnection(host, port, client)
            {
                _stream = client.GetStream()
            };

            var hs = new byte[68];
            hs[0] = 19;
            Encoding.ASCII.GetBytes("BitTorrent protocol", 0, 19, hs, 1);
            hs[5] = 0x10; // 扩展协议位（BEP-10）
            Array.Copy(infoHash, 0, hs, 28, 20);
            Array.Copy(peerId, 0, hs, 48, 20);
            await pc._stream.WriteAsync(hs, ct);

            var resp = new byte[68];
            if (!await pc.ReadExactAsync(resp, ct)) throw new IOException("握手无响应");
            if (resp[0] != 19) throw new IOException("对端协议标识错误");
            for (int i = 0; i < 20; i++)
                if (resp[28 + i] != infoHash[i]) throw new IOException("info hash 不匹配");
            pc.SupportsExtensions = (resp[25] & 0x10) != 0;
            return pc;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public void SetMetadataSize(int size) => MetadataSize = size;

    // ── 发送（串行化：多个任务可能同时发送，禁止帧交错） ──
    private async Task SendMessageAsync(byte id, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var frame = new byte[4 + 1 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, 1 + payload.Length);
        frame[4] = id;
        payload.CopyTo(frame.AsMemory(5));
        await _writeLock.WaitAsync(ct);
        try
        {
            await _stream.WriteAsync(frame, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task SendChokeAsync(CancellationToken ct) => SendMessageAsync(0, default, ct);

    public Task SendUnchokeAsync(CancellationToken ct) => SendMessageAsync(1, default, ct);

    public Task SendInterestedAsync(CancellationToken ct)
    {
        if (AmInterested) return Task.CompletedTask;
        AmInterested = true;
        return SendMessageAsync(2, default, ct);
    }

    public async Task SendHaveAsync(int piece, CancellationToken ct)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, piece);
        await SendMessageAsync(4, b, ct);
    }

    public async Task SendBitfieldAsync(BitField bf, CancellationToken ct)
        => await SendMessageAsync(5, bf.ToBytes(), ct);

    public async Task SendRequestAsync(int index, int begin, int length, CancellationToken ct)
    {
        var b = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(b, index);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(4), begin);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(8), length);
        await SendMessageAsync(6, b, ct);
    }

    public async Task SendCancelAsync(int index, int begin, int length, CancellationToken ct)
    {
        var b = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(b, index);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(4), begin);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(8), length);
        await SendMessageAsync(8, b, ct);
    }

    public async Task SendPieceAsync(int index, int begin, byte[] data, CancellationToken ct)
    {
        var b = new byte[8 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(b, index);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(4), begin);
        data.CopyTo(b.AsSpan(8));
        await SendMessageAsync(7, b, ct);
    }

    public async Task SendExtendedHandshakeAsync(int metadataSize, CancellationToken ct)
    {
        var payload = new List<byte> { 0 }; // 扩展消息：ext id 0 = 握手
        var dict = new Dictionary<string, object>
        {
            ["m"] = new Dictionary<string, object> { ["ut_metadata"] = 1 },
            ["metadata_size"] = (long)metadataSize,
            ["v"] = "Jichuan 1.0"
        };
        payload.AddRange(Bencode.Encode(dict));
        await SendMessageAsync(20, payload.ToArray(), ct);
    }

    public async Task SendMetadataRequestAsync(int piece, CancellationToken ct)
    {
        var payload = new List<byte> { 1 }; // ext id 1 = ut_metadata
        payload.AddRange(Bencode.Encode(new Dictionary<string, object>
        {
            ["msg_type"] = 0L,
            ["piece"] = (long)piece
        }));
        await SendMessageAsync(20, payload.ToArray(), ct);
    }

    // ── 接收 ──
    public async Task<PeerMessage?> ReadMessageAsync(CancellationToken ct)
    {
        var lenBuf = new byte[4];
        if (!await ReadExactAsync(lenBuf, ct)) return null;
        int len = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
        if (len < 0 || len > 4 * 1024 * 1024) throw new IOException("消息长度异常");
        if (len == 0) return new PeerMessage { Id = -1 };

        var payload = new byte[len];
        if (!await ReadExactAsync(payload, ct)) return null;

        int id = payload[0];
        switch (id)
        {
            case 4:
                return new PeerMessage { Id = 4, Index = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1)) };
            case 5:
                return new PeerMessage { Id = 5, Data = payload[1..] };
            case 6:
                return new PeerMessage
                {
                    Id = 6,
                    Index = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1)),
                    Begin = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(5)),
                    Length = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(9))
                };
            case 7:
                return new PeerMessage
                {
                    Id = 7,
                    Index = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1)),
                    Begin = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(5)),
                    Data = payload[9..]
                };
            case 8:
                return new PeerMessage
                {
                    Id = 8,
                    Index = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1)),
                    Begin = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(5)),
                    Length = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(9))
                };
            case 20:
                return new PeerMessage { Id = 20, ExtId = payload[1], Data = payload[2..] };
            default:
                return new PeerMessage { Id = id };
        }
    }

    private async Task<bool> ReadExactAsync(byte[] buffer, CancellationToken ct)
    {
        int off = 0;
        while (off < buffer.Length)
        {
            int n = await _stream.ReadAsync(buffer.AsMemory(off), ct);
            if (n == 0) return false;
            off += n;
        }
        return true;
    }

    public void Dispose()
    {
        try { _stream?.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
    }
}
