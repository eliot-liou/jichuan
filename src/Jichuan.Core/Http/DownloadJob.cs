using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jichuan.Core.Http;

public enum DownloadStatus
{
    Queued = 0,
    Probing = 1,
    Running = 2,
    Paused = 3,
    Completed = 4,
    Error = 5
}

/// <summary>任务的一个下载分段。[Start, End)，End = -1 表示未知大小流式。</summary>
public sealed class SegmentState
{
    public long Start { get; set; }
    public long End { get; set; }
    public long Done { get; set; }

    [JsonIgnore]
    public long Length => End >= 0 ? End - Start : -1;

    [JsonIgnore]
    public bool IsComplete => End < 0 || Done >= Length;
}

/// <summary>下载任务：持久化到 SavePath + ".jcs" 边车文件，支持关机续传。</summary>
public sealed class DownloadJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Url { get; set; } = "";
    public string SavePath { get; set; } = "";
    public long TotalBytes { get; set; } = -1;
    public int Threads { get; set; } = 16;
    public Dictionary<string, string> Headers { get; set; } = new();
    public List<SegmentState> Segments { get; set; } = new();
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public string? Error { get; set; }
    public double SpeedBps { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string SidecarPath => SavePath + ".jcs";

    [JsonIgnore]
    public long Downloaded
    {
        get
        {
            long sum = 0;
            foreach (var s in Segments) sum += Math.Min(Math.Max(0, s.Done), s.Length < 0 ? s.Done : s.Length);
            return sum;
        }
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(SavePath));
            if (dir != null) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(this, JsonOpts);
            File.WriteAllText(SidecarPath, json);
        }
        catch
        {
            // 边车写入失败不中断下载
        }
    }

    public static DownloadJob? Load(string sidecarPath)
    {
        try
        {
            if (!File.Exists(sidecarPath)) return null;
            var json = File.ReadAllText(sidecarPath);
            return JsonSerializer.Deserialize<DownloadJob>(json, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>下载进度快照。</summary>
public sealed class DownloadProgress
{
    public long Downloaded { get; init; }
    public long Total { get; init; }
    public double SpeedBps { get; init; }
    public DownloadStatus Status { get; init; }

    public double Percent => Total > 0 ? Math.Min(100.0, Downloaded * 100.0 / Total) : 0;
}
