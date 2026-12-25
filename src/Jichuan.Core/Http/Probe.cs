using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Jichuan.Core.Http;

/// <summary>探测结果：大小、分段支持、文件名、ETag。</summary>
public sealed record ProbeResult(
    bool AcceptsRanges,
    long TotalBytes,
    string? ETag,
    string? LastModified,
    Uri? FinalUri,
    string? ContentDisposition,
    string? ContentType);

public static class Probe
{
    /// <summary>
    /// 构造适合下载的 HttpClient：不自动解压（保持 Range 语义）、跟随重定向、高并发连接。
    /// 代理行为完全显式：proxy 为空 = 真正直连（不继承 HTTP_PROXY 环境变量 / 系统代理），
    /// proxy 非空 = 显式绑定该代理。这样「用户设的代理」与「实际生效的代理」永远一致。
    /// </summary>
    public static HttpClient CreateHttpClient(string? userAgent = null, TimeSpan? timeout = null, string? proxy = null)
    {
        bool hasProxy = !string.IsNullOrWhiteSpace(proxy);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 64,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(30),
            UseProxy = hasProxy,
            Proxy = hasProxy ? new WebProxy(NormalizeProxy(proxy!)) : null
        };
        var client = new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.TryParseAdd(
            userAgent ?? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Jichuan/1.0");
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
        return client;
    }

    /// <summary>代理地址规范化：缺协议时补 http://。</summary>
    public static string NormalizeProxy(string proxy)
    {
        proxy = proxy.Trim();
        if (proxy.Length == 0) return "";
        if (!proxy.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !proxy.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            proxy = "http://" + proxy;
        return proxy;
    }

    public static async Task<ProbeResult> ProbeAsync(
        HttpClient http, string url, IDictionary<string, string>? headers, CancellationToken ct)
    {
        // 1) 先试 HEAD
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            Apply(head, headers);
            using var resp = await http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.IsSuccessStatusCode)
            {
                long len = resp.Content.Headers.ContentLength ?? -1;
                bool ranges = HasBytesRanges(resp.Headers.AcceptRanges)
                              || resp.Content.Headers.ContentRange != null;
                var cd = resp.Content.Headers.ContentDisposition?.ToString();
                if (len > 0 || ranges || cd != null)
                {
                    return new ProbeResult(ranges, len, resp.Headers.ETag?.Tag, resp.Content.Headers.LastModified?.ToString("R"),
                        resp.RequestMessage?.RequestUri, cd, resp.Content.Headers.ContentType?.MediaType);
                }
            }
        }
        catch (HttpRequestException)
        {
            // 继续用 GET 兜底
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // 超时，继续 GET 兜底
        }

        // 2) GET Range: bytes=0-0
        using var get = new HttpRequestMessage(HttpMethod.Get, url);
        get.Headers.Range = new RangeHeaderValue(0, 0);
        Apply(get, headers);
        using var resp2 = await http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct);

        var cd2 = resp2.Content.Headers.ContentDisposition?.ToString();
        if (resp2.StatusCode == HttpStatusCode.PartialContent)
        {
            long total = resp2.Content.Headers.ContentRange?.Length ?? -1;
            return new ProbeResult(true, total, resp2.Headers.ETag?.Tag,
                resp2.Content.Headers.LastModified?.ToString("R"),
                resp2.RequestMessage?.RequestUri, cd2, resp2.Content.Headers.ContentType?.MediaType);
        }

        if (!resp2.IsSuccessStatusCode)
            throw new HttpRequestException($"探测失败：HTTP {(int)resp2.StatusCode}");

        long len2 = resp2.Content.Headers.ContentLength ?? -1;
        return new ProbeResult(false, len2, resp2.Headers.ETag?.Tag,
            resp2.Content.Headers.LastModified?.ToString("R"),
            resp2.RequestMessage?.RequestUri, cd2, resp2.Content.Headers.ContentType?.MediaType);
    }

    private static void Apply(HttpRequestMessage req, IDictionary<string, string>? headers)
    {
        if (headers == null) return;
        foreach (var kv in headers)
        {
            if (!req.Headers.TryAddWithoutValidation(kv.Key, kv.Value)
                && req.Content != null)
            {
                req.Content.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }
    }

    private static bool HasBytesRanges(IEnumerable<string>? acceptRanges)
    {
        if (acceptRanges == null) return false;
        foreach (var v in acceptRanges)
            if (v.Contains("bytes", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

/// <summary>文件名解析工具：Content-Disposition（含 RFC 5987 中文名）、URL 兜底、重名处理。</summary>
public static class FileNameUtil
{
    public static string? FromContentDisposition(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;

        // filename*=UTF-8''%E4%B8%AD%E6%96%87.zip 或 filename*=utf-8''...
        var ext = Regex.Match(header, @"filename\*\s*=\s*([^;]+)", RegexOptions.IgnoreCase);
        if (ext.Success)
        {
            var v = ext.Groups[1].Value.Trim().Trim('"');
            int q = v.IndexOf("''", StringComparison.Ordinal);
            if (q >= 0) v = v[(q + 2)..];
            try { return Sanitize(Uri.UnescapeDataString(v)); } catch { return Sanitize(v); }
        }

        var plain = Regex.Match(header, @"filename\s*=\s*(""([^""]+)""|[^;]+)", RegexOptions.IgnoreCase);
        if (plain.Success)
        {
            var v = plain.Groups[2].Success ? plain.Groups[2].Value : plain.Groups[1].Value.Trim();
            return Sanitize(v.Trim('"'));
        }
        return null;
    }

    public static string FromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            // GitHub 等直链把真实文件名放在查询参数里（URL 路径只是 GUID）：
            //   response-content-disposition=attachment; filename=xxx.exe
            //   rscd=attachment; filename=xxx.exe
            var query = uri.Query.TrimStart('?');
            foreach (var pair in query.Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                var key = Uri.UnescapeDataString(pair[..eq]).Trim();
                if (!key.Equals("response-content-disposition", StringComparison.OrdinalIgnoreCase) &&
                    !key.Equals("rscd", StringComparison.OrdinalIgnoreCase)) continue;
                var val = Uri.UnescapeDataString(pair[(eq + 1)..]).Replace('+', ' ');
                var fromCd = FromContentDisposition(val);
                if (!string.IsNullOrWhiteSpace(fromCd)) return fromCd;
            }
            var name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(name)) return Sanitize(name);
        }
        catch
        {
        }
        return "download.bin";
    }

    public static string Sanitize(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(name)) name = "download.bin";
        if (name.Length > 180) name = name[^180..];
        return name;
    }

    /// <summary>目标目录下防重名：存在则加 (1)(2)…</summary>
    public static string UniquePath(string dir, string fileName)
    {
        var path = Path.Combine(dir, fileName);
        if (!File.Exists(path)) return path;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 1; i < 10000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }
}
