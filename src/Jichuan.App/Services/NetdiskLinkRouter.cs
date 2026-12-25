using System.Text.RegularExpressions;

namespace Jichuan.App.Services;

public enum NetdiskRoute
{
    Direct,
    BaiduShare,
    OtherNetdiskShare
}

public sealed record ShareTextParse(List<string> Urls, string? Pwd);

/// <summary>
/// 根据 URL 判断走哪条路：
/// 百度网盘分享页 → 解析直链（需登录一次）；其它网盘分享页 → 提示需要登录；其余 http(s) → 本工具直链加速。
/// </summary>
public static class NetdiskLinkRouter
{
    /// <summary>从整段分享文本里抽出所有 URL/磁力与提取码（忽略文件名等普通文本行）。</summary>
    public static ShareTextParse ParseShareText(string text)
    {
        var urls = new List<string>();
        foreach (Match m in Regex.Matches(text, @"https?://[^\s]+", RegexOptions.IgnoreCase))
        {
            var u = m.Value.TrimEnd('，', '。', '）', ')', '；', ';', '、', '"', '\'', '】', ']');
            if (!urls.Contains(u)) urls.Add(u);
        }
        foreach (Match m in Regex.Matches(text, @"magnet:\?[^\s]+", RegexOptions.IgnoreCase))
            if (!urls.Contains(m.Value)) urls.Add(m.Value);

        string? pwd = null;
        var pm = Regex.Match(text, @"(提取码|密码|pwd)\s*[:：=]?\s*([A-Za-z0-9]{4})", RegexOptions.IgnoreCase);
        if (pm.Success) pwd = pm.Groups[2].Value;
        return new ShareTextParse(urls, pwd);
    }

    public static NetdiskRoute Route(string input)
    {
        if (IsBaiduShare(input)) return NetdiskRoute.BaiduShare;
        if (IsOtherNetdiskShare(input)) return NetdiskRoute.OtherNetdiskShare;
        return NetdiskRoute.Direct;
    }

    /// <summary>从"链接: https://… 提取码: qmkv"这类整段文本里抽出 URL 与提取码。</summary>
    public static bool TryExtractUrl(string raw, out string url, out string? pwd)
    {
        url = "";
        pwd = null;
        var text = raw.Trim();
        if (string.IsNullOrEmpty(text)) return false;

        var magnet = Regex.Match(text, @"magnet:\?[^\s]+", RegexOptions.IgnoreCase);
        if (magnet.Success)
        {
            url = magnet.Value;
            return true;
        }

        var m = Regex.Match(text, @"https?://[^\s]+", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        url = m.Value.TrimEnd('，', '。', '）', '）', ')', '；', ';', '、', '"', '\'');

        var pm = Regex.Match(text, @"(提取码|密码|pwd)\s*[:：=]?\s*([A-Za-z0-9]{4})", RegexOptions.IgnoreCase);
        if (pm.Success) pwd = pm.Groups[2].Value;

        if (!string.IsNullOrEmpty(pwd) &&
            (url.Contains("pan.baidu.com") || url.Contains("yun.baidu.com")) &&
            !url.Contains("pwd=", StringComparison.OrdinalIgnoreCase))
        {
            url += (url.Contains('?') ? "&" : "?") + "pwd=" + pwd;
        }
        return true;
    }

    public static bool IsBaiduShare(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        if (host != "pan.baidu.com" && host != "yun.baidu.com") return false;
        var path = uri.AbsolutePath.ToLowerInvariant();
        return path.StartsWith("/s/") || path.StartsWith("/share/") || path.Contains("/share/");
    }

    public static bool IsOtherNetdiskShare(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        var known = host is "pan.quark.cn" or "www.alipan.com" or "alipan.com"
            or "www.aliyundrive.com" or "aliyundrive.com";
        if (!known) return false;
        var path = uri.AbsolutePath.ToLowerInvariant();
        return path.StartsWith("/s/") || path.Contains("/share/");
    }

    /// <summary>是否是百度网盘的直链下载地址（可交给本工具加速，而不是分享页）。</summary>
    public static bool IsBaiduDirect(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        if (host == "d.pcs.baidu.com") return true;
        if (host == "pan.baidu.com" && uri.AbsolutePath.Contains("/api/download")) return true;
        return false;
    }
}
