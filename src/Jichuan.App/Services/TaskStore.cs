using System.IO;
using System.Text.Json;

namespace Jichuan.App.Services;

/// <summary>持久化的任务记录。</summary>
public sealed class TaskRecord
{
    public string Kind { get; set; } = "Http";
    public string Url { get; set; } = "";
    public string SaveDir { get; set; } = "";
    public string Name { get; set; } = "";
    public int Threads { get; set; } = 16;
    public Dictionary<string, string> Headers { get; set; } = new();
    public long TotalBytes { get; set; }
    public long Downloaded { get; set; }
    public string StatusText { get; set; } = "";

    /// <summary>失败原因（出错任务重启后仍可在"下载失败"分类里看到）。</summary>
    public string? Error { get; set; }

    public string? TorrentBase64 { get; set; }

    /// <summary>视频任务画质（best/480/audio）。</summary>
    public string? Quality { get; set; }

    /// <summary>下载完成后自动转换的目标格式键（mp3/webp/gif…，空 = 不转换）。</summary>
    public string? ConvertTo { get; set; }
}

/// <summary>任务列表持久化（%APPDATA%\Jichuan\tasks.json；默认路径可覆盖，便于测试）。</summary>
public static class TaskStore
{
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static string StorePath => Path.Combine(SettingsService.DataDir, "tasks.json");

    public static List<TaskRecord> Load(string? path = null)
    {
        var file = path ?? StorePath;
        try
        {
            if (!File.Exists(file)) return new List<TaskRecord>();
            return JsonSerializer.Deserialize<List<TaskRecord>>(File.ReadAllText(file), Opts)
                   ?? new List<TaskRecord>();
        }
        catch
        {
            return new List<TaskRecord>();
        }
    }

    public static void Save(IEnumerable<TaskRecord> records, string? path = null)
    {
        var file = path ?? StorePath;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(file));
            if (dir != null) Directory.CreateDirectory(dir);
            File.WriteAllText(file, JsonSerializer.Serialize(records.ToList(), Opts));
        }
        catch
        {
        }
    }
}
