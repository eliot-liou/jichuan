using System.Security.Cryptography;

namespace Jichuan.Core.Bt;

/// <summary>
/// 分片存储：按种子文件布局落盘，分片跨文件自动拆分；
/// 每个分片写完立即 SHA-1 校验，通过才记入位图。
/// </summary>
public sealed class PieceStore : IDisposable
{
    private readonly record struct FileSlot(string FullPath, long Start, long Length);

    private readonly FileSlot[] _files;
    private readonly Dictionary<string, Microsoft.Win32.SafeHandles.SafeFileHandle> _handles = new();
    private readonly object _lock = new();

    public string DownloadDir { get; }
    public int PieceLength { get; }
    public int PieceCount { get; }
    public long TotalLength { get; }
    public BitField Have { get; }
    public byte[][] PieceHashes { get; }

    private PieceStore(string dir, FileSlot[] files, long total, int pieceLength, byte[][] hashes)
    {
        DownloadDir = dir;
        _files = files;
        TotalLength = total;
        PieceLength = pieceLength;
        PieceHashes = hashes;
        PieceCount = hashes.Length;
        Have = new BitField(PieceCount);
    }

    public static PieceStore Create(TorrentInfo torrent, string downloadDir)
    {
        Directory.CreateDirectory(downloadDir);
        long start = 0;
        var slots = new List<FileSlot>(torrent.Files.Count);
        foreach (var f in torrent.Files)
        {
            var rel = string.Join(Path.DirectorySeparatorChar,
                f.Path.Split('/', '\\', StringSplitOptions.RemoveEmptyEntries)
                    .Where(p => p != "." && p != ".."));
            var full = Path.Combine(downloadDir, rel);
            slots.Add(new FileSlot(full, start, f.Length));
            start += f.Length;
        }
        var store = new PieceStore(downloadDir, slots.ToArray(), start, (int)torrent.PieceLength, torrent.PieceHashes);

        // 预分配文件
        foreach (var slot in store._files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(slot.FullPath)!);
            using var h = File.OpenHandle(slot.FullPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            RandomAccess.SetLength(h, slot.Length);
        }
        return store;
    }

    public int PieceLengthAt(int index) =>
        index == PieceCount - 1 && TotalLength % PieceLength != 0
            ? (int)(TotalLength % PieceLength)
            : PieceLength;

    /// <summary>原始写入（不校验，调试/测试用）。</summary>
    public void WriteRaw(int pieceIndex, ReadOnlySpan<byte> data)
    {
        long pos = (long)pieceIndex * PieceLength;
        WriteToFiles(pos, data);
    }

    /// <summary>校验后写入；哈希不符抛异常。</summary>
    public void WriteVerifiedPiece(int pieceIndex, byte[] data)
    {
        var expected = PieceHashes[pieceIndex];
        var actual = SHA1.HashData(data);
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException($"分片 {pieceIndex} SHA-1 校验失败");
        WriteRaw(pieceIndex, data);
        lock (_lock) Have[pieceIndex] = true;
    }

    /// <summary>读回一个分片（用于续传校验/测试）。</summary>
    public byte[] ReadPiece(int pieceIndex)
    {
        int len = PieceLengthAt(pieceIndex);
        var buf = new byte[len];
        ReadFromFiles((long)pieceIndex * PieceLength, buf);
        return buf;
    }

    private void WriteToFiles(long offset, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            foreach (var slot in _files)
            {
                if (data.Length == 0) break;
                if (offset >= slot.Start + slot.Length) continue;
                long local = offset - slot.Start;
                if (local < 0) continue;
                int chunk = (int)Math.Min(data.Length, slot.Length - local);
                if (chunk <= 0) continue;
                var handle = GetHandle(slot.FullPath);
                RandomAccess.Write(handle, data[..chunk], local);
                data = data[chunk..];
                offset += chunk;
            }
        }
    }

    private void ReadFromFiles(long offset, byte[] buffer)
    {
        lock (_lock)
        {
            int written = 0;
            foreach (var slot in _files)
            {
                if (written >= buffer.Length) break;
                if (offset >= slot.Start + slot.Length) continue;
                long local = offset - slot.Start;
                if (local < 0) continue;
                int chunk = (int)Math.Min(buffer.Length - written, slot.Length - local);
                if (chunk <= 0) continue;
                var handle = GetHandle(slot.FullPath);
                RandomAccess.Read(handle, buffer.AsSpan(written, chunk), local);
                written += chunk;
            }
        }
    }

    private Microsoft.Win32.SafeHandles.SafeFileHandle GetHandle(string path)
    {
        if (_handles.TryGetValue(path, out var h)) return h;
        h = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        _handles[path] = h;
        return h;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var h in _handles.Values) h.Dispose();
            _handles.Clear();
        }
    }
}
