using System.Net;
using System.Text;

namespace Jichuan.Core.Bt;

public sealed record TrackerPeer(IPAddress Address, int Port);

public sealed record TrackerAnnounceResult(
    List<TrackerPeer> Peers, int IntervalSeconds, string? TrackerId, string? FailureReason = null);

/// <summary>HTTP(S) Tracker announce（BEP-3 兼容，compact 协议）。</summary>
public static class TrackerClient
{
    public static async Task<TrackerAnnounceResult> AnnounceHttpAsync(
        HttpClient http, string announceUrl, byte[] infoHash, byte[] peerId, int port,
        long uploaded, long downloaded, long left, CancellationToken ct, string? eventName = "started")
    {
        var q = new StringBuilder(announceUrl);
        q.Append(announceUrl.Contains('?') ? '&' : '?');
        q.Append("info_hash=").Append(PercentEncode(infoHash));
        q.Append("&peer_id=").Append(PercentEncode(peerId));
        q.Append("&port=").Append(port);
        q.Append("&uploaded=").Append(uploaded);
        q.Append("&downloaded=").Append(downloaded);
        q.Append("&left=").Append(left);
        q.Append("&compact=1");
        if (eventName != null) q.Append("&event=").Append(eventName);

        using var resp = await http.GetAsync(q.ToString(), ct);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        var dict = (Dictionary<string, object>)Bencode.Decode(bytes, out _);

        var peers = new List<TrackerPeer>();
        if (dict.TryGetValue("peers", out var peersObj))
        {
            if (peersObj is byte[] compact)
            {
                for (int i = 0; i + 6 <= compact.Length; i += 6)
                    peers.Add(new TrackerPeer(new IPAddress(compact.AsSpan(i, 4)), (compact[i + 4] << 8) | compact[i + 5]));
            }
            else if (peersObj is List<object> list)
            {
                foreach (var item in list)
                {
                    if (item is not Dictionary<string, object> d) continue;
                    var ipStr = d.TryGetValue("ip", out var ipObj) ? Encoding.UTF8.GetString((byte[])ipObj) : null;
                    var p = d.TryGetValue("port", out var pObj) ? (int)(long)pObj : 0;
                    if (ipStr != null && p > 0 && IPAddress.TryParse(ipStr, out var addr))
                        peers.Add(new TrackerPeer(addr, p));
                }
            }
        }
        int interval = dict.TryGetValue("interval", out var iv) ? (int)(long)iv : 1800;
        string? trackerId = dict.TryGetValue("tracker id", out var tid) ? Encoding.UTF8.GetString((byte[])tid) : null;
        string? failure = dict.TryGetValue("failure reason", out var fr) ? Encoding.UTF8.GetString((byte[])fr) : null;
        return new TrackerAnnounceResult(peers, interval, trackerId, failure);
    }

    /// <summary>RFC 1738 风格百分号编码（info_hash / peer_id 按原始字节编码）。</summary>
    public static string PercentEncode(byte[] data)
    {
        var sb = new StringBuilder(data.Length * 3);
        foreach (var b in data)
        {
            bool unreserved = (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || (b >= '0' && b <= '9')
                              || b == '-' || b == '_' || b == '.' || b == '~';
            if (unreserved) sb.Append((char)b);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>解析 udp://host:port 形式的 tracker 地址。</summary>
    public static (string Host, int Port) ParseUdpUrl(string url)
    {
        var s = url["udp://".Length..];
        int slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        int colon = s.LastIndexOf(':');
        if (colon <= 0) throw new FormatException($"无效 UDP tracker 地址: {url}");
        return (s[..colon], int.Parse(s[(colon + 1)..]));
    }
}
