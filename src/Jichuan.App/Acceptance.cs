using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Jichuan.Core.Bt;
using Jichuan.Core.Http;
using Jichuan.Core.Transfer;

namespace Jichuan.App;

/// <summary>
/// 真实网络验收（需要联网）：直链真实下载、跨盘拷贝对比、BT 真实 swarm。
/// 用法：Jichuan.exe --acceptance [--only-url] [--only-bt]（结果写入 exe 目录 acceptance.log）
/// </summary>
public static class Acceptance
{
    private const string Url = "https://proof.ovh.net/files/10Mb.dat";

    public static int Run()
    {
        var logPath = Path.Combine(AppContext.BaseDirectory, "acceptance.log");
        try { if (File.Exists(logPath)) File.Delete(logPath); } catch { }

        bool onlyBt = Environment.GetCommandLineArgs().Contains("--only-bt");
        bool onlyUrl = Environment.GetCommandLineArgs().Contains("--only-url");

        void Log(string s)
        {
            try { File.AppendAllText(logPath, s + "\n"); } catch { }
        }

        int fails = 0;
        void Check(string name, bool ok, string detail = "")
        {
            Log((ok ? "PASS  " : "FAIL  ") + name + (detail.Length > 0 ? "  " + detail : ""));
            if (!ok) fails++;
        }

        try
        {
            Task.Run(() => RunAsync(Check, Log, onlyBt, onlyUrl)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log("FATAL " + ex);
            fails++;
        }

        Log(fails == 0 ? "ACCEPTANCE DONE 0" : $"ACCEPTANCE DONE {fails}");
        return fails == 0 ? 0 : 1;
    }

    private static async Task RunAsync(Action<string, bool, string> check, Action<string> log, bool onlyBt = false, bool onlyUrl = false)
    {
        var http = Probe.CreateHttpClient();
        var work = Path.Combine(AppContext.BaseDirectory, "accept-work");
        try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        Directory.CreateDirectory(work);
        log("WORK " + work);

        // 选一个可写的第二磁盘做跨盘目标（逐级回退）
        string? secondDrive = null;
        foreach (var cand in new[] { @"D:\jichuan-accept-test", @"G:\jichuan-accept-test", @"C:\jichuan-accept-test" })
        {
            try
            {
                Directory.CreateDirectory(cand);
                secondDrive = cand;
                break;
            }
            catch
            {
            }
        }
        log("跨盘目标: " + (secondDrive ?? "（无第二磁盘可写，退化为同盘对比）"));

        // ── 1. 直链真实下载 ──
        if (!onlyBt)
        {
        ProbeResult? probe = null;
        try
        {
            probe = await Probe.ProbeAsync(http, Url, null, CancellationToken.None);
            log($"probe: ranges={probe.AcceptsRanges} size={probe.TotalBytes}");
        }
        catch (Exception ex)
        {
            log("probe FAIL " + ex.Message);
        }
        check("直链探测成功", probe != null && probe.TotalBytes > 0,
            probe == null ? "" : $"size={FormatSize(probe.TotalBytes)}");

        if (probe != null && probe.TotalBytes > 0)
        {
            async Task<(DownloadStatus St, double Sec, DownloadJob Job)> Dl(int threads, string name)
            {
                var job = new DownloadJob
                {
                    Url = Url,
                    SavePath = Path.Combine(work, name),
                    Threads = threads
                };
                var dl = new SegmentedDownloader(http, new DownloadOptions
                {
                    Threads = threads,
                    MinSegmentSize = 512 * 1024
                });
                var sw = Stopwatch.StartNew();
                var st = await dl.RunAsync(job, null, CancellationToken.None);
                sw.Stop();
                return (st, sw.Elapsed.TotalSeconds, job);
            }

            var r8 = await Dl(8, "real-8.bin");
            var r1 = await Dl(1, "real-1.bin");
            check("8 线程真实下载完成", r8.St == DownloadStatus.Completed && File.Exists(r8.Job.SavePath),
                $"{r8.St} {r8.Sec:F1}s 分段={r8.Job.Segments.Count}");
            check("单线程真实下载完成", r1.St == DownloadStatus.Completed, $"{r1.St} {r1.Sec:F1}s");
            check("8 线程确实分段", r8.Job.Segments.Count > 1, $"segs={r8.Job.Segments.Count}");

            if (File.Exists(r8.Job.SavePath) && File.Exists(r1.Job.SavePath))
            {
                var h8 = SHA256.HashData(File.ReadAllBytes(r8.Job.SavePath));
                var h1 = SHA256.HashData(File.ReadAllBytes(r1.Job.SavePath));
                check("多线程与单线程下载内容一致", h8.SequenceEqual(h1), h8.SequenceEqual(h1) ? "" : "哈希不一致");            }
            log($"直链速度：单线程 {r1.Sec:F1}s vs 8 线程 {r8.Sec:F1}s（公网服务器不限速时二者接近属正常）");
        }
        }

        // ── 2. 跨盘传输（F: 工作区 → 第二磁盘），并与 File.Copy 对比 ──
        if (!onlyBt && !onlyUrl)
        {
        try
        {
            var srcDir = Path.Combine(work, "src");
            Directory.CreateDirectory(srcDir);
            var chunk = new byte[256 * 1024];
            new Random(42).NextBytes(chunk);
            var big = Path.Combine(srcDir, "big.bin");
            await using (var fs = new FileStream(big, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                for (int i = 0; i < 1024; i++) await fs.WriteAsync(chunk); // 256 MB
            }

            var dstDir = secondDrive ?? Path.Combine(work, "dst");
            Directory.CreateDirectory(dstDir);
            log($"跨盘：{Path.GetPathRoot(big)} -> {Path.GetPathRoot(dstDir)}");

            var tjob = TransferJobFactory.CreateFromDirectory(srcDir, dstDir, ConflictPolicy.Overwrite);
            tjob.Verify = true;
            var eng = new TransferEngine();
            var sw = Stopwatch.StartNew();
            var st = await Task.Run(() => eng.RunAsync(tjob, null, CancellationToken.None));
            sw.Stop();

            var copied = Path.Combine(dstDir, "big.bin");
            var ok = st == TransferStatus.Completed && File.Exists(copied);
            var hSrc = SHA256.HashData(File.ReadAllBytes(big));
            var hDst = SHA256.HashData(File.ReadAllBytes(copied));
            check("跨盘传输完成且哈希一致", ok && hSrc.SequenceEqual(hDst),
                $"{st} {sw.Elapsed.TotalSeconds:F1}s {FormatSize(tjob.TotalBytes)}");

            var baseline = Path.Combine(dstDir, "big-copy.bin");
            var sw2 = Stopwatch.StartNew();
            File.Copy(big, baseline, true);
            sw2.Stop();
            check("跨盘速度不劣于资源管理器（≤1.5 倍）",
                sw.Elapsed.TotalSeconds <= sw2.Elapsed.TotalSeconds * 1.5 + 1.0,
                $"疾传 {sw.Elapsed.TotalSeconds:F1}s / File.Copy {sw2.Elapsed.TotalSeconds:F1}s");

            try { Directory.Delete(dstDir, true); } catch { }
        }
        catch (Exception ex)
        {
            check("跨盘传输", false, ex.Message);
        }
        }

        // ── 3. BT 真实 swarm：自动找官方种子（只验证能找到真实 peer 并收到数据） ──
        if (!onlyUrl)
        {
        try
        {
            var torrentUrl = await FindTorrentUrlAsync(http, log);
            check("找到官方种子下载地址", torrentUrl != null, torrentUrl ?? "");
            if (torrentUrl != null)
            {
                var torrentBytes = await http.GetByteArrayAsync(torrentUrl);
                File.WriteAllBytes(Path.Combine(work, "ubuntu.torrent"), torrentBytes);
                log($"种子大小 {torrentBytes.Length} B: {torrentUrl}");

                await using var engine = new BtEngine(new BtOptions { PipelineDepth = 8 });
                engine.LoadTorrent(torrentBytes);
                var btDir = Path.Combine(work, "bt");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var state = await engine.RunAsync(btDir, null, cts.Token);

                long downloaded = 0;
                int have = 0;
                if (engine.Store != null)
                {
                    have = engine.Store.Have.HaveCount;
                    for (int i = 0; i < engine.Store.PieceCount; i++)
                        if (engine.Store.Have[i]) downloaded += engine.Store.PieceLengthAt(i);
                }
                check("BT 真实网络连接到 peer", engine.PeerCount > 0, $"peers={engine.PeerCount}");
                check("BT 真实网络收到数据", downloaded > 0, $"{FormatSize(downloaded)} have={have} state={state}");
                log("BT 发现日志：" + string.Join(" | ", engine.DebugLog.Take(14)));
                try { Directory.Delete(btDir, true); } catch { }
            }
        }
        catch (Exception ex)
        {
            check("BT 真实网络", false, ex.Message);
        }
        }

        try { Directory.Delete(work, true); } catch { }
    }

    /// <summary>从官方发布目录里抓取种子链接（Debian 优先，其次 Ubuntu）。</summary>
    private static async Task<string?> FindTorrentUrlAsync(HttpClient http, Action<string> log)
    {
        var dirs = new[]
        {
            "https://cdimage.debian.org/debian-cd/current/amd64/bt-cd/",
            "https://releases.ubuntu.com/24.04/",
            "https://cdimage.ubuntu.com/releases/24.04/release/"
        };
        foreach (var dir in dirs)
        {
            try
            {
                var html = await http.GetStringAsync(dir);
                var matches = System.Text.RegularExpressions.Regex.Matches(html, "href=\"([^\"]+\\.torrent)\"");
                if (matches.Count > 0)
                {
                    var rel = matches[0].Groups[1].Value;
                    var full = new Uri(new Uri(dir), rel).ToString();
                    log($"目录 {dir} 发现种子：{rel}");
                    return full;
                }
                log($"目录 {dir} 无 .torrent 链接");
            }
            catch (Exception ex)
            {
                log($"目录 {dir} 访问失败：{ex.Message}");
            }
        }
        return null;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:F1} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
    }
}
