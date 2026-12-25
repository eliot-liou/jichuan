using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Jichuan.App.Services;

public sealed record HandoffResult(bool Opened, string Message);

/// <summary>
/// 把百度网盘分享链接交给本机已登录的百度网盘客户端处理。
/// 只做「调用」，不读取客户端登录态/Cookie。
/// </summary>
public static class BaiduClientHandoff
{
    public static string? FindClientExe()
    {
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var path in new[]
                     {
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                         @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
                     })
            {
                try
                {
                    using var key = hive.OpenSubKey(path);
                    if (key == null) continue;
                    foreach (var name in key.GetSubKeyNames())
                    {
                        using var sub = key.OpenSubKey(name);
                        if (sub == null) continue;
                        var dn = sub.GetValue("DisplayName")?.ToString() ?? "";
                        if (!dn.Contains("百度网盘") && !dn.Contains("BaiduNetdisk")) continue;
                        var icon = sub.GetValue("DisplayIcon")?.ToString();
                        var loc = sub.GetValue("InstallLocation")?.ToString();
                        foreach (var cand in new[]
                                 {
                                     icon,
                                     string.IsNullOrEmpty(loc) ? null : Path.Combine(loc, "BaiduNetdisk.exe")
                                 })
                        {
                            var exe = ExtractExe(cand);
                            if (exe != null && File.Exists(exe)) return exe;
                        }
                    }
                }
                catch
                {
                }
            }
        }

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var candidates = new[]
        {
            @"F:\BaiduNetdisk\BaiduNetdisk.exe",
            Path.Combine(pf, "Baidu", "BaiduNetdisk", "BaiduNetdisk.exe"),
            Path.Combine(pf86, "Baidu", "BaiduNetdisk", "BaiduNetdisk.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Baidu", "BaiduNetdisk", "BaiduNetdisk.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static HandoffResult Open(string url)
    {
        var exe = FindClientExe();
        if (exe == null)
        {
            TryCopy(url);
            return new HandoffResult(false,
                "未检测到本机百度网盘客户端。已把分享链接复制到剪贴板，安装客户端后可直接粘贴打开。");
        }

        try
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Arguments = "\"" + url + "\""
            });
            return new HandoffResult(true,
                "已把分享链接交给本机百度网盘客户端。\n\n" +
                "说明：分享链接由客户端下载，速度取决于你的网盘账号/客户端限速，本工具不接管这段传输。\n" +
                "如果希望本工具多线程加速，请在客户端或浏览器中复制该文件的「下载直链」，再粘贴到「新建下载」。");
        }
        catch (Exception ex)
        {
            TryCopy(url);
            return new HandoffResult(false,
                "启动百度网盘客户端失败：" + ex.Message + "\n已把分享链接复制到剪贴板。");
        }
    }

    private static string? ExtractExe(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        var s = icon.Trim();
        if (s.StartsWith("\""))
        {
            int end = s.IndexOf('"', 1);
            if (end > 0) s = s[1..end];
        }
        else
        {
            int comma = s.IndexOf(',');
            if (comma > 0) s = s[..comma];
        }
        return File.Exists(s) ? s : null;
    }

    private static void TryCopy(string url)
    {
        try { Clipboard.SetText(url); } catch { }
    }
}
