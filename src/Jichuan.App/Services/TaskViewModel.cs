using Jichuan.App.Mvvm;
using Jichuan.Core.Bt;
using Jichuan.Core.Http;
using Jichuan.Core.Transfer;

namespace Jichuan.App.Services;

public enum TaskKind
{
    Http,
    Bt,
    Transfer,
    Video
}

public sealed class TaskViewModel : ObservableObject
{
    public Guid Id { get; } = Guid.NewGuid();
    public TaskKind Kind { get; init; }
    public string Url { get; init; } = "";
    public string SaveDir { get; init; } = "";
    public int Threads { get; init; } = 16;

    public string KindText => Kind switch
    {
        TaskKind.Bt => "BT 磁力",
        TaskKind.Transfer => "本地传输",
        TaskKind.Video => "视频",
        _ => "直链"
    };

    // ── 视频任务字段 ──
    /// <summary>视频画质（best/480/audio）。</summary>
    public string Quality { get; set; } = "best";
    /// <summary>视频引擎进程句柄（用于暂停时终止进程，yt-dlp 支持 .part 断点续传）。</summary>
    public Process? VideoProc { get; set; }

    /// <summary>下载完成后自动转换的目标格式键（mp3/webp/gif…，空 = 不转换）。</summary>
    public string? ConvertTo { get; set; }

    // ── 本地传输任务字段 ──
    /// <summary>传输来源显示（单文件路径 / 文件夹路径 / N 个文件摘要）。</summary>
    public string Src { get; init; } = "";
    /// <summary>传输目标目录。</summary>
    public string Dst { get; init; } = "";
    public int FileCount { get; init; }
    public DownloadStatus HttpStatus { get; private set; } = DownloadStatus.Queued;
    public BtState BtStatus { get; private set; } = BtState.Idle;

    private string _name = "";
    public string Name
    {
        get => _name;
        set => Set(ref _name, value);
    }

    private long _total;
    public long TotalBytes
    {
        get => _total;
        set { if (Set(ref _total, value)) { OnPropertyChanged(nameof(Percent)); OnPropertyChanged(nameof(Fraction)); OnPropertyChanged(nameof(SizeText)); } }
    }

    private long _downloaded;
    public long DownloadedBytes
    {
        get => _downloaded;
        set
        {
            if (Set(ref _downloaded, value))
            {
                OnPropertyChanged(nameof(Percent));
                OnPropertyChanged(nameof(Fraction));
                OnPropertyChanged(nameof(SizeText));
                OnPropertyChanged(nameof(EtaText));
            }
        }
    }

    private double _speed;
    public double SpeedBps
    {
        get => _speed;
        set
        {
            if (Set(ref _speed, value))
            {
                OnPropertyChanged(nameof(SpeedText));
                OnPropertyChanged(nameof(EtaText));
                OnPropertyChanged(nameof(EtaCellText));
                OnPropertyChanged(nameof(SpeedCellText));
            }
        }
    }

    public double PeakSpeedBps { get; private set; }
    public DateTime StartTime { get; private set; } = DateTime.Now;
    public List<double> SpeedHistory { get; } = new(120);

    private string? _sha256;
    /// <summary>下载完成后计算的 SHA-256（详情页展示）。</summary>
    public string? Sha256
    {
        get => _sha256;
        set { if (Set(ref _sha256, value)) OnPropertyChanged(nameof(ShaDisplay)); }
    }
    public string ShaDisplay => string.IsNullOrEmpty(_sha256) ? "—" : (_sha256 == "计算中…" ? "计算中…" : "SHA-256 · " + _sha256);

    public int PeerCount { get; private set; }

    public double AverageSpeedBps
    {
        get
        {
            double sec = (DateTime.Now - StartTime).TotalSeconds;
            return sec > 0.5 && DownloadedBytes > 0 ? DownloadedBytes / sec : 0;
        }
    }

    public string PeakSpeedText => SpeedBpsText(PeakSpeedBps);
    public string AverageSpeedText => SpeedBpsText(AverageSpeedBps);

    public string ElapsedText
    {
        get
        {
            var t = DateTime.Now - StartTime;
            if (t.TotalHours >= 1) return $"{t.Hours} 小时 {t.Minutes} 分";
            if (t.TotalMinutes >= 1) return $"{t.Minutes} 分 {t.Seconds} 秒";
            return $"{Math.Max(0, t.TotalSeconds):F0} 秒";
        }
    }

    private static string SpeedBpsText(double bps)
        => bps > 0 ? FormatSize((long)bps) + "/s" : "—";

    private void TrackSpeed(double bps)
    {
        if (bps > PeakSpeedBps) PeakSpeedBps = bps;
        SpeedHistory.Add(bps);
        if (SpeedHistory.Count > 120) SpeedHistory.RemoveAt(0);
        OnPropertyChanged(nameof(PeakSpeedText));
        OnPropertyChanged(nameof(AverageSpeedText));
        OnPropertyChanged(nameof(ElapsedText));
        OnPropertyChanged(nameof(SpeedHistory));
    }

    private string _statusText = "等待中";
    public string StatusText
    {
        get => _statusText;
        set
        {
            if (Set(ref _statusText, value))
            {
                OnPropertyChanged(nameof(SpeedCellText));
                OnPropertyChanged(nameof(EtaCellText));
                OnPropertyChanged(nameof(IsRunningNow));
            }
        }
    }

    private string? _error;
    public string? Error
    {
        get => _error;
        set { if (Set(ref _error, value)) OnPropertyChanged(nameof(HasError)); }
    }

    public bool HasError => !string.IsNullOrEmpty(Error);

    public string SavePathDisplay => Job?.SavePath ?? SaveDir;
    public string SourceDisplay => Url;
    public string ThreadsDisplay => Kind == TaskKind.Bt ? (PeerCount > 0 ? $"{PeerCount} 节点" : "—") : Threads.ToString();
    public string SidecarDisplay => Job != null && File.Exists(Job.SidecarPath) ? "断点已保存，可续传" : "—";

    public double Percent => TotalBytes > 0 ? Math.Clamp(DownloadedBytes * 100.0 / TotalBytes, 0, 100) : 0;
    public double Fraction => Percent / 100.0;

    public string SizeText => TotalBytes > 0
        ? $"{FormatSize(DownloadedBytes)} / {FormatSize(TotalBytes)}"
        : FormatSize(DownloadedBytes);

    public string SpeedText => SpeedBps > 0 ? FormatSize((long)SpeedBps) + "/s" : "—";

    /// <summary>速度列文案（与 Electron homeRowHtml 的 speedCol 一致）。</summary>
    public bool IsRunningNow => StatusText is "下载中" or "获取元数据中" or "传输中";
    public string SpeedCellText => StatusText switch
    {
        "下载中" or "获取元数据中" or "传输中" => SpeedBps > 0 ? FormatSize((long)SpeedBps) + "/s" : "—",
        "已完成" => "峰值 " + FormatSize((long)PeakSpeedBps) + "/s",
        "出错" => "出错",
        "已暂停" => "已暂停",
        _ => "等待中"
    };

    /// <summary>剩余时间列文案（与 Electron etaOf 一致：完成后显示用时）。</summary>
    public string EtaCellText => StatusText == "已完成"
        ? string.IsNullOrWhiteSpace(ElapsedText) ? "—" : $"用时 {ElapsedText}"
        : StatusText == "下载中" || StatusText == "传输中" ? (string.IsNullOrWhiteSpace(EtaText) ? "—" : EtaText)
        : "—";

    public string EtaText
    {
        get
        {
            if (SpeedBps <= 1 || TotalBytes <= 0 || DownloadedBytes >= TotalBytes) return "";
            double sec = (TotalBytes - DownloadedBytes) / SpeedBps;
            if (sec < 60) return $"{sec:F0} 秒";
            if (sec < 3600) return $"{sec / 60:F0} 分钟";
            return $"{sec / 3600:F1} 小时";
        }
    }

    // 运行时对象（由服务管理）
    public CancellationTokenSource? Cts { get; set; }
    public DownloadJob? Job { get; set; }
    public BtEngine? BtEngine { get; set; }
    public byte[]? TorrentBytes { get; set; }
    public bool IsPaused => Cts == null || Cts.IsCancellationRequested;

    /// <summary>本地传输进度回填（复用下载的 进度条/速度/ETA 绑定链路）。</summary>
    public void ApplyTransferProgress(TransferProgress p)
    {
        TotalBytes = p.Total;
        DownloadedBytes = p.Done;
        SpeedBps = p.SpeedBps;
        if (StatusText != "传输中") StatusText = "传输中";
    }

    /// <summary>本地传输结束：写入最终状态。</summary>
    public void FinishTransfer(TransferStatus status, string? error)
    {
        SpeedBps = 0;
        StatusText = status switch
        {
            TransferStatus.Completed => "已完成",
            TransferStatus.Error => "出错",
            TransferStatus.Paused => "已暂停",
            _ => "已暂停"
        };
        if (status == TransferStatus.Error) Error = error;
    }

    public void ApplyProgress(DownloadProgress p)
    {
        // 用户已点暂停（Cts 已取消）：字节数照常落，但忽略引擎取消前残留上报的速度/状态，
        // 防止行被顶回「下载中」导致 暂停/开始 按钮闪烁（点暂停像没反应的根因）
        bool pausePending = Cts?.IsCancellationRequested == true;
        HttpStatus = pausePending ? DownloadStatus.Paused : p.Status;
        if (StartTime == DateTime.Now && p.Downloaded == 0) StartTime = DateTime.Now;
        TotalBytes = Math.Max(p.Total, p.Downloaded);
        DownloadedBytes = p.Downloaded;
        SpeedBps = pausePending ? 0 : p.SpeedBps;
        TrackSpeed(pausePending ? 0 : p.SpeedBps);
        StatusText = pausePending
            ? "已暂停"
            : p.Status switch
            {
                DownloadStatus.Probing => "探测中",
                DownloadStatus.Running => "下载中",
                DownloadStatus.Paused => "已暂停",
                DownloadStatus.Completed => "已完成",
                DownloadStatus.Error => "出错",
                _ => "等待中"
            };
    }

    /// <summary>视频引擎进度回填（复用下载的 进度条/速度/ETA 绑定链路）。</summary>
    public void ApplyVideoProgress(VideoProgress vp)
    {
        if (Cts?.IsCancellationRequested == true) return;    // 暂停后忽略残留上报
        if (vp.TotalBytes > 0) TotalBytes = vp.TotalBytes;
        DownloadedBytes = (long)(vp.Percent / 100.0 * Math.Max(vp.TotalBytes, 1));
        SpeedBps = vp.SpeedBps;
        TrackSpeed(vp.SpeedBps);
        StatusText = "下载中";
    }

    public void ApplyBtProgress(BtProgress p, BtEngine engine)    {
        BtStatus = p.State;
        if (engine.Torrent != null && string.IsNullOrEmpty(Name) == false && Name.StartsWith("磁力"))
            Name = engine.Torrent.Name;
        TotalBytes = p.Total;
        DownloadedBytes = p.Downloaded;
        SpeedBps = p.SpeedBps;
        TrackSpeed(p.SpeedBps);
        PeerCount = p.Peers;
        OnPropertyChanged(nameof(ThreadsDisplay));
        StatusText = p.State switch
        {
            BtState.Metadata => "获取元数据中",
            BtState.Downloading => "下载中",
            BtState.Seeding => "做种中",
            BtState.Paused => "已暂停",
            BtState.Completed => "已完成",
            BtState.Error => "出错",
            _ => "等待中"
        };
        if (!string.IsNullOrEmpty(p.Error)) Error = p.Error;
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024.0:F2} GB";
    }
}
