using System.Buffers;
using System.Net;
using Jichuan.Core.Common;

namespace Jichuan.Core.Http;

public sealed record DownloadOptions
{
    public int Threads { get; init; } = 16;
    /// <summary>小于该大小的文件不分段。</summary>
    public long MinSegmentSize { get; init; } = 2 * 1024 * 1024;
    public int BufferSize { get; init; } = 64 * 1024;
    public long GlobalRateLimitBps { get; init; }
    public int MaxRetries { get; init; } = 5;
    public int ProgressIntervalMs { get; init; } = 100;
}

/// <summary>
/// 多线程分段下载引擎：
/// - Range 分段并发（每个分段独占一个 HTTP 连接）
/// - 断点续传（.jcs 边车记录每段进度）
/// - 失败自动重试（指数退避，从失败点续传）
/// - 全局限速
/// </summary>
public sealed class SegmentedDownloader
{
    private readonly HttpClient _http;
    private readonly DownloadOptions _opt;

    public SegmentedDownloader(HttpClient http, DownloadOptions? options = null)
    {
        _http = http;
        _opt = options ?? new DownloadOptions();
    }

    public async Task<ProbeResult> ProbeAsync(DownloadJob job, CancellationToken ct)
    {
        var result = await Probe.ProbeAsync(_http, job.Url, job.Headers, ct);
        if (job.TotalBytes <= 0) job.TotalBytes = result.TotalBytes;
        if (job.ETag == null) job.ETag = result.ETag;
        if (job.LastModified == null) job.LastModified = result.LastModified;
        if (string.IsNullOrEmpty(job.SavePath)) job.SavePath = FileNameUtil.FromUrl(result.FinalUri?.ToString() ?? job.Url);
        return result;
    }

    public async Task<DownloadStatus> RunAsync(
        DownloadJob job, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var meter = new SpeedMeter();
        var limiter = new RateLimiter(_opt.GlobalRateLimitBps);
        long lastReport = 0;

        void Report(bool force = false)
        {
            if (!force)
            {
                var now = Environment.TickCount64;
                var prev = Interlocked.Read(ref lastReport);
                if (now - prev < _opt.ProgressIntervalMs) return;
                if (Interlocked.CompareExchange(ref lastReport, now, prev) != prev) return;
            }
            job.SpeedBps = meter.Bps;
            progress?.Report(new DownloadProgress
            {
                Downloaded = job.Downloaded,
                Total = Math.Max(job.TotalBytes, job.Downloaded),
                SpeedBps = meter.Bps,
                Status = job.Status
            });
        }

        try
        {
            // 0. 字节已全部就位（如暂停瞬间恰好写完最后一个分段）：
            //    跳过任何网络请求直接标记完成，避免对已满分段再发非法 Range 请求
            if (job.TotalBytes > 0 && job.Downloaded >= job.TotalBytes &&
                job.Segments.Count > 0 && job.Segments.All(s => s.IsComplete))
            {
                job.Status = DownloadStatus.Completed;
                job.Error = null;
                try { if (File.Exists(job.SidecarPath)) File.Delete(job.SidecarPath); } catch { }
                Report(force: true);
                return job.Status;
            }

            // 1. 未探测过则探测
            if (job.TotalBytes <= 0 || job.Segments.Count == 0)
            {
                job.Status = DownloadStatus.Probing;
                var probe = await ProbeAsync(job, ct);
                if (string.IsNullOrEmpty(job.SavePath))
                    job.SavePath = FileNameUtil.FromUrl(job.Url);
                if (job.Segments.Count == 0)
                    job.Segments = BuildSegments(job.TotalBytes, probe.AcceptsRanges, job.Threads);
            }

            // 2. 打开文件
            var fullPath = Path.GetFullPath(job.SavePath);
            var dir = Path.GetDirectoryName(fullPath);
            if (dir != null) Directory.CreateDirectory(dir);
            job.SavePath = fullPath;
            using var fh = File.OpenHandle(fullPath, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.ReadWrite, FileOptions.Asynchronous);
            if (job.TotalBytes > 0) RandomAccess.SetLength(fh, job.TotalBytes);

            job.Status = DownloadStatus.Running;
            job.Error = null;
            Report(force: true);

            // 3. 并发下载各分段（每个工作线程依次领取未完成分段）
            int next = -1;
            var segments = job.Segments;
            int workerCount = Math.Max(1, Math.Min(_opt.Threads, segments.Count));
            var workers = new List<Task>(workerCount);
            for (int w = 0; w < workerCount; w++)
            {
                workers.Add(Task.Run(async () =>
                {
                    while (true)
                    {
                        int i = Interlocked.Increment(ref next);
                        if (i >= segments.Count) break;
                        if (segments[i].IsComplete) continue; // 已满分段跳过，禁止对它发非法 Range(from>to)
                        await DownloadSegmentAsync(fh, job, segments[i], meter, limiter, Report, ct);
                    }
                }, ct));
            }
            await Task.WhenAll(workers);

            // 4. 完整性检查
            if (job.TotalBytes > 0 && job.Downloaded < job.TotalBytes)
                throw new IOException($"下载不完整：{job.Downloaded}/{job.TotalBytes} 字节");

            job.Status = DownloadStatus.Completed;
            try { if (File.Exists(job.SidecarPath)) File.Delete(job.SidecarPath); } catch { }
            Report(force: true);
            return job.Status;
        }
        catch (OperationCanceledException)
        {
            job.Status = DownloadStatus.Paused;
            job.Save();
            Report(force: true);
            return job.Status;
        }
        catch (Exception ex)
        {
            var msg = ex.Message;
            // 常见失效场景给出可读提示：GitHub 等直链带签名有时效，过期后 403/410；
            // Range(from>to) 属于内部边界竞态（已满分段被重复领取），旧版本可能触发
            if (msg.Contains("403") || msg.Contains("410"))
                msg += "（下载链接可能已过期或失效，请删除任务后重新新建下载获取新链接）";
            job.Status = DownloadStatus.Error;
            job.Error = msg;
            job.Save();
            Report(force: true);
            return job.Status;
        }
    }

    private List<SegmentState> BuildSegments(long total, bool acceptsRanges, int threads)
    {
        if (!acceptsRanges || total <= 0)
        {
            return new List<SegmentState> { new() { Start = 0, End = total > 0 ? total : -1 } };
        }
        long maxPieces = Math.Max(1, total / Math.Max(1, _opt.MinSegmentSize));
        int n = (int)Math.Min(Math.Max(1, threads), Math.Min(maxPieces, 64));
        if (n <= 1) return new List<SegmentState> { new() { Start = 0, End = total } };

        var segs = new List<SegmentState>(n);
        long size = total / n;
        long rem = total % n;
        long start = 0;
        for (int i = 0; i < n; i++)
        {
            long len = size + (i < rem ? 1 : 0);
            segs.Add(new SegmentState { Start = start, End = start + len });
            start += len;
        }
        return segs;
    }

    private async Task DownloadSegmentAsync(
        Microsoft.Win32.SafeHandles.SafeFileHandle fh, DownloadJob job, SegmentState seg,
        SpeedMeter meter, RateLimiter limiter, Action<bool> report, CancellationToken ct)
    {
        bool singleStream = job.Segments.Count == 1;
        int attempts = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(_opt.BufferSize);
        try
        {
            while (true)
            {
                try
                {
                    long offset = seg.Start + seg.Done;
                    bool resuming = seg.Done > 0;

                    using var req = new HttpRequestMessage(HttpMethod.Get, job.Url);
                    foreach (var kv in job.Headers)
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);

                    // 续传（已下载部分 > 0）必须带 Range 头：
                    // 否则服务器返回全量 200 内容，被写到「已下载字节数」偏移处 → 文件内容整体错位损坏。
                    // 单段首次下载不带 Range（部分服务器不支持 Range 会直接拒绝）。
                    bool ranged = !singleStream || resuming;
                    if (ranged)
                    {
                        string rangeSpec = seg.End >= 0
                            ? $"bytes={offset}-{seg.End - 1}"
                            : $"bytes={offset}-";
                        req.Headers.TryAddWithoutValidation("Range", rangeSpec);
                    }

                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    bool partial = resp.StatusCode == HttpStatusCode.PartialContent;
                    if (partial)
                    {
                        // 正常：响应体正好是 [offset, seg.End) 这一段
                    }
                    else if (resp.StatusCode == HttpStatusCode.OK && singleStream)
                    {
                        if (resuming)
                        {
                            // 服务器忽略了 Range 头（返回 200 全量）：必须从头重下，
                            // 否则会把全量数据写到 offset 处造成内容错位。
                            seg.Done = 0;
                            offset = seg.Start;
                            RandomAccess.SetLength(fh, 0);
                            if (job.TotalBytes > 0) RandomAccess.SetLength(fh, job.TotalBytes);
                        }
                        else
                        {
                            // 单段首次下载：服务器返回全量内容，写入起点为 seg.Start
                            seg.Done = 0;
                            offset = seg.Start;
                        }
                    }
                    else if (!singleStream)
                    {
                        throw new IOException($"服务器返回 {(int)resp.StatusCode}（请求 206 分段），不支持分段下载");
                    }
                    else
                    {
                        throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
                    }

                    await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                    while (seg.End < 0 || seg.Done < seg.Length)
                    {
                        int want = _opt.BufferSize;
                        if (seg.End >= 0) want = (int)Math.Min(want, seg.Length - seg.Done);
                        int read = await stream.ReadAsync(buffer.AsMemory(0, want), ct);
                        if (read <= 0) break;

                        int n = seg.End >= 0 ? (int)Math.Min(read, seg.Length - seg.Done) : read;
                        await RandomAccess.WriteAsync(fh, buffer.AsMemory(0, n), offset, ct);
                        seg.Done += n;
                        offset += n;
                        meter.Add(n);
                        report(false);
                        await limiter.AcquireAsync(n, ct);
                        if (seg.End >= 0 && seg.Done >= seg.Length) break;
                    }
                    attempts = 0;
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception) when (++attempts <= _opt.MaxRetries)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(8, attempts)), ct);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
