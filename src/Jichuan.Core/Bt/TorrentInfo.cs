using System.Security.Cryptography;
using System.Text;

namespace Jichuan.Core.Bt;

public sealed class TorrentFileEntry
{
    public string Path { get; init; } = "";
    public long Length { get; init; }
}

public sealed class TorrentInfo
{
    public string Name { get; init; } = "";
    public long PieceLength { get; init; }
    public byte[][] PieceHashes { get; init; } = Array.Empty<byte[]>();
    public List<TorrentFileEntry> Files { get; init; } = new();
    public List<string> Trackers { get; init; } = new();
    public byte[] InfoHash { get; init; } = Array.Empty<byte>();
    public byte[]? RawInfo { get; init; }
    public string? SourcePath { get; init; }

    public long TotalLength => Files.Sum(f => f.Length);
    public int PieceCount => PieceHashes.Length;

    /// <summary>解析 .torrent 文件字节。</summary>
    public static TorrentInfo Parse(byte[] torrentBytes)
    {
        var root = (Dictionary<string, object>)Bencode.Decode(torrentBytes, out _);
        var (infoOff, infoLen) = Bencode.FindTopLevelRange(torrentBytes, "info");
        var rawInfo = torrentBytes.AsSpan(infoOff, infoLen).ToArray();
        var info = (Dictionary<string, object>)root["info"];

        var trackers = new List<string>();
        if (root.TryGetValue("announce", out var ann) && ann is byte[] annBytes)
            trackers.Add(Encoding.UTF8.GetString(annBytes));
        if (root.TryGetValue("announce-list", out var annList) && annList is List<object> tiers)
        {
            foreach (var tier in tiers)
                if (tier is List<object> tierList)
                    foreach (var t in tierList)
                        if (t is byte[] tb) trackers.Add(Encoding.UTF8.GetString(tb));
        }

        return Build(rawInfo, info, trackers, null);
    }

    /// <summary>从磁力元数据（原始 info dict）构造。</summary>
    public static TorrentInfo FromRawInfo(byte[] rawInfo, List<string>? trackers = null)
    {
        var info = (Dictionary<string, object>)Bencode.Decode(rawInfo, out _);
        return Build(rawInfo, info, trackers ?? new List<string>(), null);
    }

    private static TorrentInfo Build(byte[] rawInfo, Dictionary<string, object> info,
        List<string> trackers, string? sourcePath)
    {
        var name = info.TryGetValue("name", out var n) ? Encoding.UTF8.GetString((byte[])n) : "unnamed";
        long pieceLength = info.TryGetValue("piece length", out var pl) ? (long)pl : 0;
        var piecesRaw = info.TryGetValue("pieces", out var p) ? (byte[])p : Array.Empty<byte>();
        var hashes = new List<byte[]>(piecesRaw.Length / 20);
        for (int i = 0; i + 20 <= piecesRaw.Length; i += 20)
            hashes.Add(piecesRaw.AsSpan(i, 20).ToArray());

        var files = new List<TorrentFileEntry>();
        if (info.TryGetValue("length", out var single))
        {
            files.Add(new TorrentFileEntry { Path = name, Length = (long)single });
        }
        else if (info.TryGetValue("files", out var filesObj) && filesObj is List<object> fileList)
        {
            foreach (var f in fileList)
            {
                if (f is not Dictionary<string, object> fd) continue;
                long len = (long)fd["length"];
                var path = string.Join("/", ((List<object>)fd["path"]).Select(x => Encoding.UTF8.GetString((byte[])x)));
                files.Add(new TorrentFileEntry { Path = name + "/" + path, Length = len });
            }
        }

        return new TorrentInfo
        {
            Name = name,
            PieceLength = pieceLength,
            PieceHashes = hashes.ToArray(),
            Files = files,
            Trackers = trackers,
            InfoHash = SHA1.HashData(rawInfo),
            RawInfo = rawInfo,
            SourcePath = sourcePath
        };
    }

    /// <summary>解析磁力链接：xt=urn:btih:hex|base32，dn 名称，tr 列表。</summary>
    public static (byte[] InfoHash, string? Name, List<string> Trackers) ParseMagnet(string magnet)
    {
        if (!magnet.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("不是磁力链接");
        var query = magnet["magnet:?".Length..];
        byte[]? hash = null;
        string? name = null;
        var trackers = new List<string>();
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq];
            var val = Uri.UnescapeDataString(part[(eq + 1)..]);
            switch (key)
            {
                case "xt" when val.StartsWith("urn:btih:", StringComparison.OrdinalIgnoreCase):
                    var h = val["urn:btih:".Length..];
                    hash = h.Length == 40 ? HexToBytes(h) : h.Length == 32 ? Base32Decode(h) : null;
                    break;
                case "dn":
                    name = val;
                    break;
                case "tr":
                    trackers.Add(val);
                    break;
            }
        }
        if (hash == null || hash.Length != 20) throw new FormatException("磁力链接缺少有效的 btih 哈希");
        return (hash, name, trackers);
    }

    public static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    public static byte[] HexToBytes(string hex)
    {
        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        return bytes;
    }

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] Base32Decode(string input)
    {
        input = input.TrimEnd('=').ToUpperInvariant();
        var output = new List<byte>(input.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in input)
        {
            int v = Base32Alphabet.IndexOf(c);
            if (v < 0) throw new FormatException("非法 base32 字符");
            buffer = (buffer << 5) | v;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }
        return output.ToArray();
    }

    public static string Base32Encode(byte[] data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) sb.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }
}
