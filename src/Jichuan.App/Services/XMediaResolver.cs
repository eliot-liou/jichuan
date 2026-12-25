using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jichuan.App.Services;

/// <summary>X 媒体解析结果：Kind = photo | animated_gif | video。</summary>
public sealed record XMedia(string Kind, string Url, string Name);

/// <summary>
/// X(Twitter) 媒体解析：status 链接（含 /photo/N）→ 公开 syndication 接口拿媒体直链。
/// animated_gif → mp4 直链（平台 GIF 实为视频）；video → 最高码率 mp4；photo → 原图直链。
/// 接口受限（如登录限定推文）或网络失败返回 null，调用方回退视频引擎。
/// </summary>
public static class XMediaResolver
{
    private static readonly Regex StatusRegex = new(
        @"(?:x\.com|twitter\.com)/[A-Za-z0-9_]+/status/(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string UA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";

    public static bool Matches(string url) => StatusRegex.IsMatch(url);

    /// <summary>X 的媒体 CDN（video/pbs/ton.twimg.com）在境内被墙，其直链下载必须走代理。</summary>
    public static bool NeedsProxyFor(string url)
    {
        try { return new Uri(url).Host.EndsWith("twimg.com", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    public static async Task<XMedia?> ResolveAsync(string url, string? proxy, CancellationToken ct)
    {
        try
        {
            var m = StatusRegex.Match(url);
            if (!m.Success) return null;
            var id = m.Groups[1].Value;

            using var handler = BuildHandler(proxy);
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://cdn.syndication.twimg.com/tweet-result?id={id}&lang=en&token=a");
            req.Headers.UserAgent.ParseAdd(UA);
            using var resp = await http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();

            var json = await resp.Content.ReadAsStringAsync(ct);
            var doc = JsonSerializer.Deserialize<JsonElement>(json);
            if (!doc.TryGetProperty("mediaDetails", out var media) || media.GetArrayLength() == 0)
                return null; // 受限推文 → 回退视频引擎

            var first = media.EnumerateArray().First();
            var type = first.GetProperty("type").GetString() ?? "";
            var mediaUrl = first.GetProperty("media_url_https").GetString() ?? "";

            if (type == "animated_gif" || type == "video")
            {
                // 动图/视频：取最高码率 mp4 直链
                string? best = null;
                int bestRate = -1;
                foreach (var v in first.GetProperty("video_info").GetProperty("variants").EnumerateArray())
                {
                    if (!v.GetProperty("content_type").GetString()!.Contains("mp4")) continue;
                    var rate = v.TryGetProperty("bitrate", out var b) ? b.GetInt32() : 0;
                    if (rate > bestRate)
                    {
                        bestRate = rate;
                        best = v.GetProperty("url").GetString();
                    }
                }
                if (string.IsNullOrEmpty(best)) return null;
                var name = Path.GetFileName(new Uri(best).AbsolutePath);
                return new XMedia(type == "animated_gif" ? "animated_gif" : "video", best, name);
            }

            if (type == "photo")
            {
                // 静态图：取原图直链（name=orig）
                var ext = Path.GetExtension(new Uri(mediaUrl).AbsolutePath).TrimStart('.');
                if (string.IsNullOrEmpty(ext)) ext = "jpg";
                var best = mediaUrl + $"?format={ext}&name=orig";
                var name = Path.GetFileNameWithoutExtension(new Uri(mediaUrl).AbsolutePath) + "." + ext;
                return new XMedia("photo", best, name);
            }

            return null;
        }
        catch (Exception ex)
        {
            // 静默回退视频引擎；Trace 供诊断（默认无监听器，不影响应用）
            System.Diagnostics.Trace.WriteLine("XMediaResolver resolve failed: " + ex.Message);
            return null;
        }
    }

    private static HttpClientHandler BuildHandler(string? proxy)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        };
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            var p = proxy.Trim();
            if (!p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !p.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                p = "http://" + p;
            try { handler.Proxy = new System.Net.WebProxy(p); handler.UseProxy = true; } catch { }
        }
        return handler;
    }
}
