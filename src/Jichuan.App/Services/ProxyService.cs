using Microsoft.Win32;

namespace Jichuan.App.Services;

/// <summary>
/// 代理生效规则：开启「跟随系统」时每次下载实时读取 Windows 系统代理
/// （注册表 HKCU\Internet Settings，系统代理切换无需重启本程序）；
/// 关闭时使用「设置」里手动填写的 ProxyUrl。
/// </summary>
public static class ProxyService
{
    /// <summary>当前应使用的代理地址（空 = 直连）。</summary>
    public static string GetEffective()
    {
        if (App.Settings.FollowSystemProxy) return ReadSystemProxy();
        return App.Settings.ProxyUrl?.Trim() ?? "";
    }

    /// <summary>读取 Windows 系统代理（ProxyEnable + ProxyServer）。</summary>
    public static string ReadSystemProxy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            var enable = (key?.GetValue("ProxyEnable") as int?) ?? 0;
            if (enable == 0) return "";
            var server = (key?.GetValue("ProxyServer") as string)?.Trim() ?? "";
            if (server.Length == 0) return "";

            // 每协议格式：http=127.0.0.1:8080;https=127.0.0.1:8443 → 优先 https，其次 http
            if (server.Contains('='))
            {
                string? http = null;
                foreach (var part in server.Split(';'))
                {
                    var kv = part.Split('=', 2);
                    if (kv.Length != 2 || kv[1].Trim().Length == 0) continue;
                    if (kv[0].Equals("https", StringComparison.OrdinalIgnoreCase)) return kv[1].Trim();
                    if (kv[0].Equals("http", StringComparison.OrdinalIgnoreCase)) http = kv[1].Trim();
                }
                return http ?? "";
            }
            return server;
        }
        catch
        {
            return "";
        }
    }
}
