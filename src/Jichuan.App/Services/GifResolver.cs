using System.Text;
using System.Text.RegularExpressions;

namespace Jichuan.App.Services;

/// <summary>
/// GIF 页面解析：把 Giphy / Tenor / Imgur / Reddit / 微博 等 GIF 页面链接
/// 解析成 .gif 图片直链，再交给普通 HTTP 多线程引擎下载（保持原 GIF 格式）。
/// .gif 直链无需解析，直接可下（IsGifUrl 仅用于识别，AddPlainUrl 本身就能下载）。
/// </summary>
public static class GifResolver
{
    private static readonly Regex GifPageHostRegex = new(
        @"(?:^|\.)(giphy\.com|tenor\.com|imgur\.com|reddit\.com|redd\.it|weibo\.com|weibo\.cn|sinaimg\.cn)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>从 giphy 页面地址里抠出 GIF id：/gifs/标签-标签-{id} 或 /gifs/{id}。</summary>
    private static readonly Regex GiphySlugRegex = new(
        @"giphy\.com/gifs/(?:detail/)?([a-z0-9-]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>og:image / twitter:image / JSON-LD contentUrl 指向 .gif 的元数据。</summary>
    private static readonly Regex MetaGifRegex = new(
        @"(?:property|name)=""(?:og:image|twitter:image)""\s+content=""(https?://[^""]+?\.gif(?:\?[^""]*)?)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ContentUrlGifRegex = new(
        @"""contentUrl""\s*:\s*""(https?:\\?/\\?/[^""]+?\.gif(?:\?[^""]*)?)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>页面 HTML 里出现的任意 .gif 直链。</summary>
    private static readonly Regex AnyGifRegex = new(
        @"https?://[a-zA-Z0-9.\-_~]+(?:/[a-zA-Z0-9.\-_~@%]+)+\.gif(?:\?[a-zA-Z0-9&=_\-~.%]*)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string UA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";

    /// <summary>是否为 .gif 图片直链。</summary>
    public static bool IsGifUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https")) return false;
        var path = uri.AbsolutePath;
        return path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>是否为已知 GIF 站点的页面链接（需要先解析出 .gif 直链）。</summary>
    public static bool IsGifPageUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https")) return false;
        return GifPageHostRegex.IsMatch(uri.Host);
    }

    /// <summary>
    /// 解析 GIF 页面，返回已验证可用的 .gif 直链。
    /// 校验规则：HTTP 200/206 且 Content-Type 为 image/gif。
    /// </summary>
    public static async Task<string> ResolveAsync(string url, string? proxy, CancellationToken ct)
    {
        url = url.Trim();
        if (IsGifUrl(url)) return url;

        var html = await DownloadTextAsync(url, proxy, ct);

        var candidates = new List<string>();

        // 1) Giphy 专用：用页面地址里的 id 拼 media 直链（最可靠）
        var gm = GiphySlugRegex.Match(url);
        if (gm.Success)
        {
            var id = gm.Groups[1].Value.Split('-').Last();
            candidates.Add($"https://media.giphy.com/media/{id}/giphy.gif");
        }

        // 2) og:image / twitter:image / JSON-LD contentUrl
        foreach (Match m in MetaGifRegex.Matches(html))
            candidates.Add(UnescapeUrl(m.Groups[1].Value));
        foreach (Match m in ContentUrlGifRegex.Matches(html))
            candidates.Add(UnescapeUrl(m.Groups[1].Value));

        // 3) 页面全文扫描（微博 CDN、Reddit 内嵌 JSON 等）
        foreach (Match m in AnyGifRegex.Matches(html))
            candidates.Add(UnescapeUrl(m.Value));

        candidates = candidates
            .Where(u => !IsSiteAsset(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (await IsRealGifAsync(candidate, proxy, ct)) return candidate;
        }

        throw new InvalidOperationException(
            "页面里没有找到可下载的 GIF 图片（可能需要登录，或该站点的动图实为视频格式）");
    }

    private static string UnescapeUrl(string u) =>
        u.Replace("\\/", "/").Replace("\\u0026", "&").Trim();

    /// <summary>排除站点自带静态图（logo / 图标 / 精灵图），避免解析失败时误下站点装饰图。</summary>
    private static bool IsSiteAsset(string url)
    {
        var lower = url.ToLowerInvariant();
        return lower.Contains("/static/") || lower.Contains("logo") || lower.Contains("favicon") ||
               lower.Contains("sprite") || lower.Contains("/emoji") || lower.Contains("/icons/");
    }

    private static HttpClientHandler BuildHandler(string? proxy)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            var p = proxy.Trim();
            if (!p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !p.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                p = "http://" + p;
            try { handler.Proxy = new WebProxy(p); handler.UseProxy = true; } catch { }
        }
        return handler;
    }

    private static async Task<string> DownloadTextAsync(string url, string? proxy, CancellationToken ct)
    {
        using var handler = BuildHandler(proxy);
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(UA);
        req.Headers.Referrer = new Uri("https://www.google.com/");
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        // 只读前 2MB，避免误抓超大页面
        var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int read, total = 0;
        while ((read = await stream.ReadAsync(buf, ct)) > 0)
        {
            ms.Write(buf, 0, read);
            total += read;
            if (total >= 2 * 1024 * 1024) break;
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>用 1 字节 Range 请求探测：必须是 200/206 且 Content-Type 为 image/gif。</summary>
    private static async Task<bool> IsRealGifAsync(string url, string? proxy, CancellationToken ct)
    {
        try
        {
            using var handler = BuildHandler(proxy);
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UA);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode != HttpStatusCode.OK && resp.StatusCode != HttpStatusCode.PartialContent)
                return false;
            var type = resp.Content.Headers.ContentType?.MediaType ?? "";
            return type.Contains("image/gif", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
