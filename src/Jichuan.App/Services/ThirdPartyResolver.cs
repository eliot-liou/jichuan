using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jichuan.App.Services;

public sealed record ThirdPartyResolve(string Url, string? Name);

/// <summary>
/// 第三方网盘解析服务（用户自行配置地址）：
/// POST JSON {"url":"分享链接","pwd":"提取码"} → 响应 JSON/文本中包含直链（dlink/url/link/download_url）。
/// 程序不内置任何破解服务，只做通用对接；未配置时回退到本地客户端。
/// </summary>
public static class ThirdPartyResolver
{
    public static bool IsConfigured => !string.IsNullOrWhiteSpace(App.Settings.ResolverUrl);

    public static async Task<ThirdPartyResolve> ResolveAsync(
        string shareUrl, string? pwd, string endpoint, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Jichuan/1.0");

        var payload = JsonSerializer.Serialize(new
        {
            url = shareUrl,
            pwd = pwd ?? "",
            shareUrl
        });

        using var resp = await http.PostAsync(endpoint,
            new StringContent(payload, Encoding.UTF8, "application/json"), ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"解析服务返回 HTTP {(int)resp.StatusCode}");

        var url = ExtractUrl(text);
        if (string.IsNullOrEmpty(url))
            throw new InvalidOperationException("解析服务未返回直链（响应中找不到 dlink/url）：" +
                                                text[..Math.Min(300, text.Length)]);

        return new ThirdPartyResolve(url, ExtractName(text));
    }

    private static string? ExtractUrl(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var found = FindUrl(doc.RootElement);
            if (!string.IsNullOrEmpty(found)) return found;
        }
        catch
        {
        }

        var m = Regex.Match(text, @"https?://[^\s""'\\]+");
        return m.Success ? m.Value.Replace("\\/", "/") : null;
    }

    private static string? FindUrl(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var name in new[] { "dlink", "url", "link", "download_url", "downloadUrl", "real_url" })
                {
                    if (el.TryGetProperty(name, out var v))
                    {
                        var found = FindUrl(v);
                        if (!string.IsNullOrEmpty(found)) return found;
                    }
                }
                foreach (var p in el.EnumerateObject())
                {
                    var found = FindUrl(p.Value);
                    if (!string.IsNullOrEmpty(found)) return found;
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray())
                {
                    var found = FindUrl(item);
                    if (!string.IsNullOrEmpty(found)) return found;
                }
                break;
            case JsonValueKind.String:
                var s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s) &&
                    (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    return s;
                break;
        }
        return null;
    }

    private static string? ExtractName(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            foreach (var name in new[] { "name", "filename", "file_name", "server_filename" })
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                    return v.GetString();
            }
        }
        catch
        {
        }
        return null;
    }
}
