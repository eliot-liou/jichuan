using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jichuan.App.Theme;

namespace Jichuan.App.Services;

public sealed class AppSettings
{
    public ThemeId Theme { get; set; } = ThemeId.ProfessionalTech;
    public int DefaultThreads { get; set; } = 16;
    public string DownloadDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>第三方网盘解析服务地址（可选，留空则交给本地客户端）。</summary>
    public string ResolverUrl { get; set; } = "";

    /// <summary>全局下载限速（MB/s，0 表示不限速）。</summary>
    public int SpeedLimitMB { get; set; } = 0;

    /// <summary>视频下载代理（如 127.0.0.1:7890；留空直连，仅视频引擎使用）。</summary>
    public string ProxyUrl { get; set; } = "";

    /// <summary>跟随系统代理：开启后每次下载实时读取 Windows 系统代理（覆盖手动 ProxyUrl）。</summary>
    public bool FollowSystemProxy { get; set; } = false;
}

public static class SettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DataDir
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("JICHUAN_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(custom)) return custom;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Jichuan");
        }
    }

    public static string TasksPath => Path.Combine(DataDir, "tasks.json");

    private static string SettingsPath => Path.Combine(DataDir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOpts)
                       ?? new AppSettings();
        }
        catch
        {
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOpts));
        }
        catch
        {
        }
    }
}
