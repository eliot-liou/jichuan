using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Jichuan.Core.Http;
using Jichuan.Core.Transfer;

int passed = 0, failed = 0;
void Check(string name, bool cond, string? detail = null)
{
    if (cond) { passed++; Console.WriteLine($"PASS  {name}"); }
    else { failed++; Console.WriteLine($"FAIL  {name}  {detail}"); }
}

var root = Path.Combine(AppContext.BaseDirectory, "testdata");
if (Directory.Exists(root)) Directory.Delete(root, true);
Directory.CreateDirectory(root);

// 生成确定性数据
static byte[] MakeData(int size)
{
    var d = new byte[size];
    for (int i = 0; i < size; i++) d[i] = (byte)(i * 31 + 7);
    return d;
}

var http = Probe.CreateHttpClient();

// ────────────────────────────── 测试 1：多线程提速 ──────────────────────────────
{
    var data = MakeData(8 * 1024 * 1024);
    using var server = new MiniServer(data, throttleBps: 2 * 1024 * 1024);
    var url = $"http://127.0.0.1:{server.Port}/file.bin";

    async Task<(double seconds, DownloadJob job)> Download(int threads, string name)
    {
        var job = new DownloadJob
        {
            Url = url,
            SavePath = Path.Combine(root, name),
            Threads = threads
        };
        var dl = new SegmentedDownloader(http, new DownloadOptions
        {
            Threads = threads,
            MinSegmentSize = 512 * 1024,
            BufferSize = 64 * 1024
        });
        var sw = Stopwatch.StartNew();
        var status = await dl.RunAsync(job, null, CancellationToken.None);
        sw.Stop();
        if (status != DownloadStatus.Completed)
            throw new Exception($"下载失败 {status}: {job.Error}");
        return (sw.Elapsed.TotalSeconds, job);
    }

    var single = await Download(1, "single.bin");
    var multi = await Download(8, "multi.bin");
    Console.WriteLine($"      单线程 {single.seconds:F2}s · 8 线程 {multi.seconds:F2}s（服务器每连接限速 2 MB/s）");

    var singleHash = await HashFile(single.job.SavePath);
    var multiHash = await HashFile(multi.job.SavePath);
    var dataHash = await HashBytes(data);

    Check("单线程下载内容正确", singleHash.SequenceEqual(dataHash));
    Check("8 线程下载内容正确", multiHash.SequenceEqual(dataHash));
    Check("多线程明显提速（≥3 倍）",
        single.seconds >= multi.seconds * 3.0,
        $"{single.seconds:F2}s vs {multi.seconds:F2}s");
    Check("8 线程确实分成了多段", multi.job.Segments.Count == 8, $"segments={multi.job.Segments.Count}");
    Check("完成后边车文件已清理", !File.Exists(multi.job.SidecarPath));
}

// ────────────────────────────── 测试 2：暂停 + 断点续传 ──────────────────────────────
{
    var data = MakeData(16 * 1024 * 1024);
    using var server = new MiniServer(data, throttleBps: 1024 * 1024);
    var url = $"http://127.0.0.1:{server.Port}/big.bin";

    var job = new DownloadJob
    {
        Url = url,
        SavePath = Path.Combine(root, "resume.bin"),
        Threads = 8
    };
    var dl = new SegmentedDownloader(http, new DownloadOptions
    {
        Threads = 8,
        MinSegmentSize = 512 * 1024
    });

    using var cts1 = new CancellationTokenSource();
    var progress = new Progress<DownloadProgress>(p =>
    {
        if (p.Percent >= 30) cts1.Cancel();
    });

    var status1 = await dl.RunAsync(job, progress, cts1.Token);
    Check("暂停后状态为 Paused", status1 == DownloadStatus.Paused, $"{status1}");
    Check("暂停后边车文件已保存", File.Exists(job.SidecarPath));
    long atPause = job.Downloaded;
    Check("暂停时有已下载数据（25%-90%）", atPause > data.Length * 0.25 && atPause < data.Length * 0.95,
        $"{atPause}/{data.Length}");
    Console.WriteLine($"      暂停时已下载 {atPause / 1024.0 / 1024.0:F1} / {data.Length / 1024.0 / 1024.0:F1} MB");

    var resumed = DownloadJob.Load(job.SidecarPath);
    Check("边车可重新加载", resumed != null && resumed!.Segments.Count == 8);
    var status2 = await dl.RunAsync(resumed!, null, CancellationToken.None);
    Check("续传后完成", status2 == DownloadStatus.Completed, $"{status2}: {resumed!.Error}");
    var finalHash = await HashFile(resumed!.SavePath);
    Check("续传后文件哈希与源一致", finalHash.SequenceEqual(await HashBytes(data)));
    Check("续传后边车已删除", !File.Exists(resumed!.SidecarPath));
}

// ────────────────────────────── 测试 3：文件名解析 ──────────────────────────────
{
    Check("RFC5987 中文文件名",
        FileNameUtil.FromContentDisposition("attachment; filename*=UTF-8''%E4%B8%AD%E6%96%87.zip") == "中文.zip");
    Check("普通引号文件名",
        FileNameUtil.FromContentDisposition("attachment; filename=\"ubuntu.iso\"") == "ubuntu.iso");
    Check("无文件名头返回 null",
        FileNameUtil.FromContentDisposition(null) == null);
    Check("URL 兜底文件名",
        FileNameUtil.FromUrl("http://example.com/downloads/ubuntu-24.04.2-desktop-amd64.iso?token=abc")
        == "ubuntu-24.04.2-desktop-amd64.iso");
    Check("非法字符被清洗",
        !FileNameUtil.Sanitize("a<b>c:d|e?.zip").Any(c => Path.GetInvalidFileNameChars().Contains(c)));
}

// ────────────────────────────── 测试 4：本地传输引擎 ──────────────────────────────
{
    var src = Path.Combine(root, "transfer-src");
    var dst = Path.Combine(root, "transfer-dst");
    Directory.CreateDirectory(Path.Combine(src, "sub"));
    var files = new Dictionary<string, byte[]>
    {
        ["big.bin"] = MakeData(20 * 1024 * 1024),
        ["sub/small.bin"] = MakeData(1 * 1024 * 1024),
        ["sub/tiny.txt"] = Encoding.UTF8.GetBytes("疾传本地传输测试 · 中文内容")
    };
    foreach (var kv in files)
        File.WriteAllBytes(Path.Combine(src, kv.Key.Replace('/', '\\')), kv.Value);

    var job = TransferJobFactory.CreateFromDirectory(src, dst, ConflictPolicy.Overwrite, move: false);
    var engine = new TransferEngine();
    var sw = Stopwatch.StartNew();
    var status = await engine.RunAsync(job, null, CancellationToken.None);
    sw.Stop();
    Console.WriteLine($"      复制 {job.TotalBytes / 1024.0 / 1024.0:F0} MB，用时 {sw.Elapsed.TotalSeconds:F2}s，共 {job.Items.Count} 个文件");

    Check("本地传输完成", status == TransferStatus.Completed, $"{status}: {job.Error}");
    bool allEqual = true;
    foreach (var kv in files)
    {
        var copied = Path.Combine(dst, kv.Key.Replace('/', '\\'));
        allEqual &= File.Exists(copied) && (await HashFile(copied)).SequenceEqual(await HashBytes(kv.Value));
    }
    Check("所有文件内容一致", allEqual);
    Check("目录结构保留", File.Exists(Path.Combine(dst, "sub", "small.bin")));

    // 重名冲突 → 重命名策略
    var job2 = TransferJobFactory.CreateFromDirectory(src, dst, ConflictPolicy.Rename, move: false);
    await engine.RunAsync(job2, null, CancellationToken.None);
    Check("重名时生成 (1) 副本", File.Exists(Path.Combine(dst, "big (1).bin")));

    // 单文件传输：CreateFromFiles 直接放进目标目录（不套文件夹）
    var singleSrc = Path.Combine(root, "single-file.bin");
    var singleData = MakeData(2 * 1024 * 1024);
    File.WriteAllBytes(singleSrc, singleData);
    var job3 = TransferJobFactory.CreateFromFiles(new[] { singleSrc }, dst);
    job3.Policy = ConflictPolicy.Overwrite;
    job3.Move = false;
    var status3 = await engine.RunAsync(job3, null, CancellationToken.None);
    Check("单文件传输完成", status3 == TransferStatus.Completed, $"{status3}: {job3.Error}");
    var singleDst = Path.Combine(dst, "single-file.bin");
    Check("单文件直接落在目标目录（不套子文件夹）",
        File.Exists(singleDst) && (await HashFile(singleDst)).SequenceEqual(await HashBytes(singleData)));

    // 单文件移动：校验后删除源
    var moveSrc = Path.Combine(root, "move-me.bin");
    var moveData = MakeData(512 * 1024);
    File.WriteAllBytes(moveSrc, moveData);
    var job4 = TransferJobFactory.CreateFromFiles(new[] { moveSrc }, dst);
    job4.Policy = ConflictPolicy.Overwrite;
    job4.Move = true;
    var status4 = await engine.RunAsync(job4, null, CancellationToken.None);
    Check("单文件移动完成", status4 == TransferStatus.Completed, $"{status4}: {job4.Error}");
    Check("单文件移动后源已删除", !File.Exists(moveSrc) &&
        (await HashFile(Path.Combine(dst, "move-me.bin"))).SequenceEqual(await HashBytes(moveData)));
}

// ────────────────────────────── 测试 5：限速器 ──────────────────────────────
{
    var data = MakeData(4 * 1024 * 1024);
    using var server = new MiniServer(data, throttleBps: 0); // 不限速
    var url = $"http://127.0.0.1:{server.Port}/fast.bin";
    var job = new DownloadJob { Url = url, SavePath = Path.Combine(root, "limited.bin"), Threads = 1 };
    var dl = new SegmentedDownloader(http, new DownloadOptions
    {
        Threads = 1,
        GlobalRateLimitBps = 2 * 1024 * 1024 // 2 MB/s
    });
    var sw = Stopwatch.StartNew();
    var status = await dl.RunAsync(job, null, CancellationToken.None);
    sw.Stop();
    Console.WriteLine($"      4 MB 限速 2 MB/s → 用时 {sw.Elapsed.TotalSeconds:F2}s");
    Check("限速时下载完成", status == DownloadStatus.Completed);
    Check("限速生效（用时 ≥ 1.6s）", sw.Elapsed.TotalSeconds >= 1.6, $"{sw.Elapsed.TotalSeconds:F2}s");
}

// ────────────────────────────── 测试 6：单分段断点续传（回归） ──────────────────────────────
// 曾经的缺陷：单分段任务（服务器不支持 Range 或文件小于分段阈值）续传时，
// 服务器返回 200 全量内容却被写到「已下载字节数」偏移处 → 文件内容整体错位。
// 关键：用非周期数据验证（周期数据会恰好对齐掩盖问题）。
Console.WriteLine();
Console.WriteLine("== 单分段续传回归 ==");
{
    // 非周期数据：xorshift 伪随机，任何错位都会被检出
    static byte[] MakeNonPeriodicData(int size)
    {
        var d = new byte[size];
        uint x = 0x12345678;
        for (int i = 0; i < size; i++)
        {
            x ^= x << 13; x ^= x >> 17; x ^= x << 5;
            d[i] = (byte)(x & 0xFF);
        }
        return d;
    }

    var data = MakeNonPeriodicData(3 * 1024 * 1024);
    using var server = new MiniServer(data, throttleBps: 3 * 1024 * 1024);
    var url = $"http://127.0.0.1:{server.Port}/single-resume.bin";

    var job = new DownloadJob
    {
        Url = url,
        SavePath = Path.Combine(root, "single-resume.bin"),
        Threads = 8
    };
    // MinSegmentSize 远大于文件 → 强制走单分段路径
    var dl = new SegmentedDownloader(http, new DownloadOptions
    {
        Threads = 8,
        MinSegmentSize = 64 * 1024 * 1024
    });

    using var cts = new CancellationTokenSource();
    var progress = new Progress<DownloadProgress>(p =>
    {
        if (p.Downloaded > data.Length / 3) cts.Cancel();
    });
    var st1 = await dl.RunAsync(job, progress, cts.Token);
    Check("单分段暂停后状态为 Paused", st1 == DownloadStatus.Paused, $"{st1}");
    Check("单分段确实只有 1 个分段", job.Segments.Count == 1, $"segments={job.Segments.Count}");
    long atPause = job.Downloaded;
    Check("暂停时已有部分数据", atPause > 0 && atPause < data.Length, $"{atPause}/{data.Length}");
    Console.WriteLine($"      暂停于 {atPause} / {data.Length} 字节");

    var resumed = DownloadJob.Load(job.SidecarPath);
    Check("单分段边车可加载", resumed != null);
    var st2 = await dl.RunAsync(resumed!, null, CancellationToken.None);
    Check("单分段续传完成", st2 == DownloadStatus.Completed, $"{st2}: {resumed!.Error}");
    var final = await HashFile(resumed!.SavePath);
    Check("单分段续传后内容逐字节一致（无错位）", final.SequenceEqual(await HashBytes(data)));
}

// ────────────────────────────── 测试 7：格式转换目录 ──────────────────────────────
Console.WriteLine();
Console.WriteLine("== 格式转换目录 ==");
{
    Check("目标格式数量充足（≥20）", Jichuan.Core.Media.FormatConverter.Targets.Count >= 20,
        $"{Jichuan.Core.Media.FormatConverter.Targets.Count}");
    Check("格式键唯一",
        Jichuan.Core.Media.FormatConverter.Targets.Select(t => t.Key).Distinct().Count()
        == Jichuan.Core.Media.FormatConverter.Targets.Count);
    Check("图片 → 静态图 + 视频目标（不含音频）",
        Jichuan.Core.Media.FormatConverter.TargetsFor(Jichuan.Core.Media.MediaKind.Image)
            .Any(t => t.Kind == Jichuan.Core.Media.MediaKind.Image)
        && Jichuan.Core.Media.FormatConverter.TargetsFor(Jichuan.Core.Media.MediaKind.Image)
            .Any(t => t.Kind == Jichuan.Core.Media.MediaKind.Video)
        && !Jichuan.Core.Media.FormatConverter.TargetsFor(Jichuan.Core.Media.MediaKind.Image)
            .Any(t => t.Kind == Jichuan.Core.Media.MediaKind.Audio));
    Check("视频 → 视频+音频目标",
        Jichuan.Core.Media.FormatConverter.TargetsFor(Jichuan.Core.Media.MediaKind.Video)
            .Any(t => t.Kind == Jichuan.Core.Media.MediaKind.Video)
        && Jichuan.Core.Media.FormatConverter.TargetsFor(Jichuan.Core.Media.MediaKind.Video)
            .Any(t => t.Kind == Jichuan.Core.Media.MediaKind.Audio));
    Check("音频 → 只给音频目标",
        Jichuan.Core.Media.FormatConverter.TargetsFor(Jichuan.Core.Media.MediaKind.Audio)
            .All(t => t.Kind == Jichuan.Core.Media.MediaKind.Audio));
    Check("动图 → 静态图 + 视频目标（不含音频）",
        Jichuan.Core.Media.FormatConverter.TargetsFor(Jichuan.Core.Media.MediaKind.Animated)
            .Any(t => t.Kind == Jichuan.Core.Media.MediaKind.Image)
        && Jichuan.Core.Media.FormatConverter.TargetsFor(Jichuan.Core.Media.MediaKind.Animated)
            .Any(t => t.Kind == Jichuan.Core.Media.MediaKind.Video)
        && !Jichuan.Core.Media.FormatConverter.TargetsFor(Jichuan.Core.Media.MediaKind.Animated)
            .Any(t => t.Kind == Jichuan.Core.Media.MediaKind.Audio));
    Check("GIF 预设 = 12fps / 480 宽（与 Filee 一致）",
        Jichuan.Core.Media.FormatConverter.Targets.First(t => t.Key == "gif").Filter!(new Jichuan.Core.Media.ConvertOptions())
            .Contains("fps=12") && Jichuan.Core.Media.FormatConverter.Targets.First(t => t.Key == "gif").Filter!(new Jichuan.Core.Media.ConvertOptions())
            .Contains("scale=480"));
    Check("ICO 目标自动缩到 256×256 以内",
        Jichuan.Core.Media.FormatConverter.Targets.First(t => t.Key == "ico").Filter!(new Jichuan.Core.Media.ConvertOptions())
            .Contains("256"));
    Check("扩展名判定正确",
        Jichuan.Core.Media.FormatConverter.KindOf("a.mp4") == Jichuan.Core.Media.MediaKind.Video
        && Jichuan.Core.Media.FormatConverter.KindOf("a.PNG") == Jichuan.Core.Media.MediaKind.Image
        && Jichuan.Core.Media.FormatConverter.KindOf("a.flac") == Jichuan.Core.Media.MediaKind.Audio
        && Jichuan.Core.Media.FormatConverter.KindOf("a.gif") == Jichuan.Core.Media.MediaKind.Animated
        && Jichuan.Core.Media.FormatConverter.KindOf("a.txt") == null);
}

// ────────────────────────────── 测试 8：BT 引擎 ──────────────────────────────
Console.WriteLine();
Console.WriteLine("== BT 引擎 ==");
var bt = await Jichuan.Core.Tests.BtTests.RunAllAsync(root);
passed += bt.Passed;
failed += bt.Failed;

Console.WriteLine();
Console.WriteLine($"结果：{passed} 通过，{failed} 失败");
return failed == 0 ? 0 : 1;

// ────────────────────────────── 工具 ──────────────────────────────
static async Task<byte[]> HashFile(string path)
{
    await using var fs = File.OpenRead(path);
    using var sha = SHA256.Create();
    return await sha.ComputeHashAsync(fs);
}

static Task<byte[]> HashBytes(byte[] data) => Task.FromResult(SHA256.HashData(data));

/// <summary>最小 HTTP/1.1 服务器：支持 HEAD / Range，可限制每连接带宽。</summary>
sealed class MiniServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly byte[] _data;
    private readonly double _bps;
    public int Port { get; }

    public MiniServer(byte[] data, double throttleBps)
    {
        _data = data;
        _bps = throttleBps;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = LoopAsync();
    }

    private async Task LoopAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); }
            catch { return; }
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            await using (var ns = client.GetStream())
            {
                var first = await ReadLineAsync(ns);
                if (first == null) return;
                var parts = first.Split(' ');
                if (parts.Length < 3) return;
                string method = parts[0];

                long rangeStart = -1, rangeEnd = -1;
                string? line;
                while ((line = await ReadLineAsync(ns)) != null && line.Length > 0)
                {
                    int i = line.IndexOf(':');
                    if (i <= 0) continue;
                    var key = line[..i].Trim().ToLowerInvariant();
                    var val = line[(i + 1)..].Trim();
                    if (key == "range" && val.StartsWith("bytes="))
                    {
                        var spec = val[6..].Split('-');
                        if (long.TryParse(spec[0], out var s)) rangeStart = s;
                        if (spec.Length > 1 && long.TryParse(spec[1], out var e)) rangeEnd = e;
                    }
                }

                long total = _data.Length;
                bool isRange = rangeStart >= 0;
                long s0 = isRange ? rangeStart : 0;
                long e0 = isRange ? (rangeEnd >= 0 ? Math.Min(rangeEnd, total - 1) : total - 1) : total - 1;
                long len = Math.Max(0, e0 - s0 + 1);

                var head = new StringBuilder();
                head.Append(isRange ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                head.Append("Accept-Ranges: bytes\r\n");
                head.Append($"Content-Length: {len}\r\n");
                if (isRange) head.Append($"Content-Range: bytes {s0}-{e0}/{total}\r\n");
                head.Append("ETag: \"test-etag-1\"\r\n");
                head.Append("Connection: close\r\n\r\n");
                await ns.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));

                if (method == "HEAD") return;

                const int chunk = 32 * 1024;
                long sent = 0;
                while (sent < len)
                {
                    int n = (int)Math.Min(chunk, len - sent);
                    await ns.WriteAsync(_data.AsMemory((int)(s0 + sent), n));
                    sent += n;
                    if (_bps > 0)
                        await Task.Delay((int)(n / _bps * 1000));
                }
            }
        }
        catch
        {
            // 客户端提前断开（暂停下载）属正常
        }
    }

    private static async Task<string?> ReadLineAsync(Stream s)
    {
        var sb = new List<byte>(256);
        var b = new byte[1];
        while (true)
        {
            int r = await s.ReadAsync(b.AsMemory(0, 1));
            if (r == 0) return sb.Count == 0 ? null : Encoding.ASCII.GetString(sb.ToArray());
            if (b[0] == (byte)'\n') return Encoding.ASCII.GetString(sb.ToArray()).TrimEnd('\r');
            sb.Add(b[0]);
            if (sb.Count > 8192) return null;
        }
    }

    public void Dispose() => _listener.Stop();
}
