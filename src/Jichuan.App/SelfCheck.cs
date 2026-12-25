using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Jichuan.App.Theme;
using Jichuan.Core.Http;

namespace Jichuan.App;

/// <summary>
/// 无界面自检：验证主题系统与核心下载引擎在本机可运行。
/// 用法：Jichuan.exe --selfcheck （退出码 0 成功；结果写入 exe 目录 selfcheck.log）
/// </summary>
public static class SelfCheck
{
    public static int Run()
    {
        var logPath = Path.Combine(AppContext.BaseDirectory, "selfcheck.log");
        try { if (File.Exists(logPath)) File.Delete(logPath); } catch { }

        void Log(string s)
        {
            try { File.AppendAllText(logPath, s + "\n"); } catch { }
        }

        int failures = 0;
        void Check(string name, bool ok, string? detail = null)
        {
            Log(ok ? $"PASS  {name}" : $"FAIL  {name}  {detail}");
            if (!ok) failures++;
        }

        try
        {
            Log("SELFCHECK START");

            // 数据目录重定向到工作区（沙箱环境无法写 %APPDATA%）
            Environment.SetEnvironmentVariable("JICHUAN_DATA_DIR",
                Path.Combine(AppContext.BaseDirectory, "selfcheck-data"));

            // 1) 六套主题全部可应用
            foreach (var t in ThemeCatalog.All)
            {
                try
                {
                    ThemeManager.Apply(t.Id);
                    Check($"主题可应用：{t.DisplayName}", true);
                }
                catch (Exception ex)
                {
                    Check($"主题可应用：{t.DisplayName}", false, ex.Message);
                }
            }
            Log("THEMES DONE");

            // 2) 本地回环 HTTP 多线程下载
            var dir = Path.Combine(AppContext.BaseDirectory, "selfcheck-tmp");
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            Directory.CreateDirectory(dir);
            Log("TMP " + dir);

            var data = new byte[2 * 1024 * 1024];
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 17 + 5);

            using var server = new CheckServer(data);
            Log("SERVER PORT " + server.Port);

            var url = $"http://127.0.0.1:{server.Port}/file.bin";
            var job = new DownloadJob
            {
                Url = url,
                SavePath = Path.Combine(dir, "check.bin"),
                Threads = 8
            };
            var http = Probe.CreateHttpClient();
            var dl = new SegmentedDownloader(http, new DownloadOptions { Threads = 8, MinSegmentSize = 256 * 1024 });

            Log("DOWNLOAD START");
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                var runTask = Task.Run(() => dl.RunAsync(job, null, cts.Token));
                var finished = Task.WhenAny(runTask, Task.Delay(25000)).GetAwaiter().GetResult();
                if (finished != runTask)
                {
                    Log($"DOWNLOAD TIMEOUT downloaded={job.Downloaded} segments={job.Segments.Count}");
                    Check("HTTP 多线程下载完成", false, "超时");
                }
                else
                {
                    var status = runTask.GetAwaiter().GetResult();
                    Log("DOWNLOAD END " + status + " downloaded=" + job.Downloaded + " segments=" + job.Segments.Count);
                    Check("HTTP 多线程下载完成", status == DownloadStatus.Completed, $"{status}: {job.Error}");
                }
            }

            if (File.Exists(job.SavePath))
            {
                using var fs = File.OpenRead(job.SavePath);
                var hash = SHA256.HashData(fs);
                Check("下载文件哈希一致", hash.SequenceEqual(SHA256.HashData(data)));
                Check("分段确实为多段", job.Segments.Count == 8, $"segments={job.Segments.Count}");
            }
            else
            {
                Check("下载文件存在", false);
            }

            // 3) 任务持久化往返
            try
            {
                var recs = new List<Services.TaskRecord>
                {
                    new()
                    {
                        Kind = "Http",
                        Url = "https://example.com/a.bin",
                        SaveDir = Path.Combine(Path.GetTempPath(), "jichuan"),
                        Name = "a.bin",
                        Threads = 8,
                        TotalBytes = 1000,
                        Downloaded = 500,
                        StatusText = "已暂停"
                    }
                };
                var storeFile = Path.Combine(AppContext.BaseDirectory, "selfcheck-tasks.json");
                Services.TaskStore.Save(recs, storeFile);
                var loaded = Services.TaskStore.Load(storeFile);
                Check("任务持久化往返（名称/进度/状态）",
                    loaded.Count == 1 && loaded[0].Name == "a.bin" && loaded[0].Downloaded == 500
                    && loaded[0].StatusText == "已暂停");
                try { File.Delete(storeFile); } catch { }
            }
            catch (Exception ex)
            {
                Check("任务持久化往返", false, ex.Message);
            }

            try { Directory.Delete(dir, true); } catch { }

            // 4) 端到端恢复：暂停任务 → 保存 → 新服务实例恢复（含边车进度）
            try
            {
                var resumeDir = Path.Combine(AppContext.BaseDirectory, "selfcheck-tmp2");
                try { if (Directory.Exists(resumeDir)) Directory.Delete(resumeDir, true); } catch { }
                Directory.CreateDirectory(resumeDir);

                // 用限速服务器制造"下载中途暂停"的稳定场景
                using var slowServer = new CheckServer(data, 512 * 1024);
                var url2 = $"http://127.0.0.1:{slowServer.Port}/resume.bin";
                var savePath = Path.Combine(resumeDir, "resume-check.bin");
                var rjob = new DownloadJob { Url = url2, SavePath = savePath, Threads = 8 };
                var rdl = new SegmentedDownloader(Probe.CreateHttpClient(),
                    new DownloadOptions { Threads = 8, MinSegmentSize = 256 * 1024 });
                using var rcts = new CancellationTokenSource();
                var runTask = Task.Run(() => rdl.RunAsync(rjob, null, rcts.Token));
                var sw = Stopwatch.StartNew();
                while (!runTask.IsCompleted && rjob.Downloaded < data.Length * 0.3 && sw.Elapsed.TotalSeconds < 20)
                    Thread.Sleep(20);
                rcts.Cancel();
                runTask.GetAwaiter().GetResult();
                Check("暂停时已保存续传边车", File.Exists(savePath + ".jcs"),
                    $"downloaded={rjob.Downloaded}");

                Services.TaskStore.Save(new List<Services.TaskRecord>
                {
                    new()
                    {
                        Kind = "Http",
                        Url = url2,
                        SaveDir = resumeDir,
                        Name = "resume-check.bin",
                        Threads = 8,
                        TotalBytes = rjob.TotalBytes,
                        Downloaded = rjob.Downloaded,
                        StatusText = "已暂停"
                    }
                });

                var svc = new Services.DownloadService(new Services.AppSettings { DownloadDir = resumeDir });
                svc.Restore();
                var restored = svc.Tasks.FirstOrDefault();
                Check("端到端恢复：任务与进度回填",
                    restored != null
                    && restored.StatusText == "已暂停"
                    && restored.DownloadedBytes > 0
                    && File.Exists(savePath + ".jcs"),
                    restored == null ? "无任务" : $"{restored.StatusText} downloaded={restored.DownloadedBytes}");
                try { Directory.Delete(resumeDir, true); } catch { }
            }
            catch (Exception ex)
            {
                Check("端到端恢复", false, ex.Message);
            }

            // 5) 链接识别：网盘分享链接 vs 普通直链
            Check("链接识别：百度分享链接走客户端",
                Services.NetdiskLinkRouter.Route("https://pan.baidu.com/s/1abcDEF") == Services.NetdiskRoute.BaiduShare);
            Check("链接识别：普通直链走加速",
                Services.NetdiskLinkRouter.Route("https://example.com/file.bin") == Services.NetdiskRoute.Direct);
            Check("链接识别：百度直链不被误判为分享页",
                Services.NetdiskLinkRouter.IsBaiduDirect("https://d.pcs.baidu.com/file/abc") &&
                Services.NetdiskLinkRouter.Route("https://d.pcs.baidu.com/file/abc") == Services.NetdiskRoute.Direct);
            Check("链接识别：其它网盘分享链接给出提示",
                Services.NetdiskLinkRouter.Route("https://pan.quark.cn/s/xyz") == Services.NetdiskRoute.OtherNetdiskShare);
            Check("链接识别：带提取码的整段文本能抽出链接",
                Services.NetdiskLinkRouter.TryExtractUrl(
                    "链接: https://pan.baidu.com/s/1Noeemw0wWIRQYaBucynw-g 提取码: qmkv", out var su, out var sp)
                && su.Contains("pan.baidu.com/s/1Noeemw0wWIRQYaBucynw-g")
                && su.Contains("pwd=qmkv") && sp == "qmkv",
                su);
            Check("链接识别：普通网址文本能抽出 URL",
                Services.NetdiskLinkRouter.TryExtractUrl("https://example.com/a.bin 下载", out var u2, out _)
                && u2 == "https://example.com/a.bin", u2);
            var shareText = "通过网盘分享的文件：3_1_01_ex_fpga_base.rar\n" +
                            "链接: https://pan.baidu.com/s/1Noeemw0wWIRQYaBucynw-g 提取码: qmkv\n" +
                            "复制这段内容";
            var parsedShare = Services.NetdiskLinkRouter.ParseShareText(shareText);
            Check("整段分享文本解析：多行+文件名+提取码",
                parsedShare.Urls.Count == 1 && parsedShare.Pwd == "qmkv" &&
                Services.NetdiskLinkRouter.Route(parsedShare.Urls[0]) == Services.NetdiskRoute.BaiduShare,
                $"urls={parsedShare.Urls.Count} pwd={parsedShare.Pwd}");

            // 6) 格式转换：内嵌 ffmpeg 就绪 + 真实转换 + 转换窗口可加载
            try
            {
                var _ = Services.YtDlpService.FfmpegPath; // 触发静态构造：注册 ffmpeg 路径提供器
                Jichuan.Core.Media.FormatConverter.EnsureFfmpeg();
                var ff = Jichuan.Core.Media.FormatConverter.FfmpegPath;
                Check("内嵌 ffmpeg 已释放就绪", File.Exists(ff), ff);

                var cvDir = Path.Combine(AppContext.BaseDirectory, "selfcheck-convert");
                try { if (Directory.Exists(cvDir)) Directory.Delete(cvDir, true); } catch { }
                Directory.CreateDirectory(cvDir);

                int RunTool(string file, string args)
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = file,
                        Arguments = args,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true
                    };
                    using var p = Process.Start(psi)!;
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(30000);
                    return p.ExitCode;
                }

                var src = Path.Combine(cvDir, "probe.mp4");
                int mk = RunTool(ff,
                    "-hide_banner -nostdin -y -f lavfi -i testsrc=size=320x240:rate=15:duration=2 " +
                    "-f lavfi -i sine=frequency=440:duration=2 -c:v libx264 -pix_fmt yuv420p -c:a aac -shortest \"" + src + "\"");
                Check("生成测试视频", mk == 0 && File.Exists(src), "exit=" + mk);

                if (mk == 0)
                {
                    var opts = new Jichuan.Core.Media.ConvertOptions();
                    foreach (var key in new[] { "mp3", "gif" })
                    {
                        var target = Jichuan.Core.Media.FormatConverter.Targets.First(t => t.Key == key);
                        // 注意：必须在 Task.Run 里跑。转换内部 await 会捕获当前 SynchronizationContext，
                        // 若在 UI 线程上同步等待，会与被阻塞的调度器互锁（假死）。
                        var res = Task.Run(() => Jichuan.Core.Media.FormatConverter
                            .ConvertAsync(src, target, cvDir, opts)).GetAwaiter().GetResult();
                        var outPath = Path.Combine(cvDir, "probe." + target.Ext.TrimStart('.'));
                        bool ok = res.Success && File.Exists(outPath) && new FileInfo(outPath).Length > 0;
                        Check($"真实转换 {key.ToUpperInvariant()}（{target.Ext}）", ok, res.Error ?? "");
                    }

                    // GIF 预设必须真的把宽度压到 480
                    var gifPath = Path.Combine(cvDir, "probe.gif");
                    if (File.Exists(gifPath))
                    {
                        var gi = Jichuan.Core.Media.FormatConverter.Probe(gifPath);
                        Check("GIF 输出宽度 = 480（Filee 内置预设）", gi != null && gi.Width == 480,
                            gi == null ? "探测失败" : $"w={gi.Width}");
                    }
                }

                // 转换窗口的 XAML 必须能正常解析（运行时错误会在这里抛出）
                try
                {
                    var win = new Views.ConvertWindow();
                    Check("格式转换窗口可加载", win != null);
                    win.Close();
                }
                catch (Exception ex)
                {
                    Check("格式转换窗口可加载", false, ex.Message);
                }

                try { Directory.Delete(cvDir, true); } catch { }
            }
            catch (Exception ex)
            {
                Check("格式转换自检", false, ex.Message);
            }

            // 7) 单分段续传回归：服务器忽略 Range（回 200 全量）时不得写坏文件
            try
            {
                var dir7 = Path.Combine(AppContext.BaseDirectory, "selfcheck-resume");
                try { if (Directory.Exists(dir7)) Directory.Delete(dir7, true); } catch { }
                Directory.CreateDirectory(dir7);

                using var ig = new CheckServer(data, 512 * 1024, ignoreRange: true);
                var url7 = $"http://127.0.0.1:{ig.Port}/ignore-range.bin";
                var savePath7 = Path.Combine(dir7, "ignore-range.bin");
                var job7 = new DownloadJob { Url = url7, SavePath = savePath7, Threads = 1 };
                var opt7 = new DownloadOptions { Threads = 1, MinSegmentSize = 64 * 1024 * 1024 };

                // 第一轮：下载到一半取消（模拟暂停）
                var dl7 = new SegmentedDownloader(Probe.CreateHttpClient(), opt7);
                using (var cts = new CancellationTokenSource())
                {
                    var t = Task.Run(() => dl7.RunAsync(job7, null, cts.Token));
                    var sw = Stopwatch.StartNew();
                    while (!t.IsCompleted && job7.Downloaded < data.Length * 0.5 && sw.Elapsed.TotalSeconds < 20)
                        Thread.Sleep(10);
                    cts.Cancel();
                    try { t.GetAwaiter().GetResult(); } catch { }
                }
                Check("单分段首轮已写入部分数据", job7.Downloaded > 0, $"downloaded={job7.Downloaded}");

                // 第二轮：续传（服务器依旧忽略 Range）
                var dl7b = new SegmentedDownloader(Probe.CreateHttpClient(), opt7);
                var st7 = Task.Run(() => dl7b.RunAsync(job7, null, CancellationToken.None))
                    .GetAwaiter().GetResult();
                bool ok7 = st7 == DownloadStatus.Completed && File.Exists(savePath7);
                bool hashOk = false;
                if (ok7)
                {
                    using var fs7 = File.OpenRead(savePath7);
                    hashOk = SHA256.HashData(fs7).SequenceEqual(SHA256.HashData(data));
                }
                Check("服务器忽略 Range 时续传不写坏文件", ok7 && hashOk,
                    $"{st7} hash={(ok7 ? (hashOk ? "一致" : "不一致") : "无文件")}");

                try { Directory.Delete(dir7, true); } catch { }
            }
            catch (Exception ex)
            {
                Check("单分段续传回归", false, ex.Message);
            }

            // 8) 文件选择对话框（COM 封送）回归：不真正弹窗，只验证接口可正常配置
            //    回归点：SetFileTypes 的数组必须按 LPArray 封送，否则「选择文件」对话框根本弹不出来
            try
            {
                Check("文件选择对话框可配置（COM 封送正确）", DialogCanConfigure());
            }
            catch (Exception ex)
            {
                Check("文件选择对话框可配置（COM 封送正确）", false, ex.Message);
            }
        }
        catch (Exception ex)
        {
            Log("EXCEPTION " + ex);
            failures++;
        }

        Log(failures == 0 ? "SELFCHECK DONE 0" : $"SELFCHECK DONE {failures}");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// 按生产代码完全相同的封送方式配置一遍 IFileOpenDialog（不 Show），
    /// 确认 SetFileTypes 不再抛「Type library is not registered」。
    /// </summary>
    private static bool DialogCanConfigure()
    {
        IFileOpenDialog? dlg = null;
        try
        {
            dlg = (IFileOpenDialog)new FileOpenDialogRCW();
            dlg.GetOptions(out uint fos);
            fos |= 0x40 | 0x800 | 0x8000 | 0x2000000 | 0x200;   // 文件多选模式
            if (dlg.SetOptions(fos) != 0) return false;
            if (dlg.SetTitle("自检") != 0) return false;
            if (dlg.SetOkButtonLabel("打开") != 0) return false;

            int hr = dlg.SetFileTypes(1, new[]
            {
                new COMDLG_FILTERSPEC { pszName = "所有文件", pszSpec = "*.*" }
            });
            return hr == 0 && dlg.SetFileTypeIndex(1) == 0;
        }
        finally
        {
            if (dlg != null) try { System.Runtime.InteropServices.Marshal.ReleaseComObject(dlg); } catch { }
        }
    }

    // ── 与 PickPathDialog.cs 生产代码一致的 COM 声明 ──
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialogRCW { }

    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr hwndOwner);
        [PreserveSig] int SetFileTypes(uint cFileTypes,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] COMDLG_FILTERSPEC[] rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise(IntPtr pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOptions(uint fos);
        [PreserveSig] int GetOptions(out uint pfos);
        [PreserveSig] int SetDefaultFolder(IntPtr psi);
        [PreserveSig] int SetFolder(IntPtr psi);
        [PreserveSig] int GetFolder(out IntPtr ppsi);
        [PreserveSig] int GetCurrentSelection(out IntPtr ppsi);
        [PreserveSig] int SetFileName(string pszName);
        [PreserveSig] int GetFileName(out IntPtr pszName);
        [PreserveSig] int SetTitle(string pszTitle);
        [PreserveSig] int SetOkButtonLabel(string pszOkButtonLabel);
        [PreserveSig] int SetFileNameLabel(string pszLabel);
        [PreserveSig] int GetResult(out IntPtr ppsi);
        [PreserveSig] int AddPlace(IntPtr psi, int fdap);
        [PreserveSig] int SetDefaultExtension(string pszDefaultExtension);
        [PreserveSig] int SetClientGuid(ref Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr pFilter);
        [PreserveSig] int GetResults(out IntPtr ppfod);
        [PreserveSig] int GetSelectedItems(out IntPtr ppsai);
    }

    /// <summary>最小 HTTP 文件服务器（支持 Range，可限速，用于自检）。</summary>
    private sealed class CheckServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[] _data;
        private readonly double _bps;
        private readonly bool _ignoreRange;
        public int Port { get; }

        public CheckServer(byte[] data, double throttleBps = 0, bool ignoreRange = false)
        {
            _data = data;
            _bps = throttleBps;
            _ignoreRange = ignoreRange;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            // 必须在无同步上下文的线程池上运行：否则续体会被派发回被阻塞的 UI 线程
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                try
                {
                    var c = await _listener.AcceptTcpClientAsync();
                    _ = HandleAsync(c);
                }
                catch
                {
                    return;
                }
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                await using (var ns = client.GetStream())
                {
                    var line = await ReadLineAsync(ns);
                    if (line == null) return;
                    var parts = line.Split(' ');
                    if (parts.Length < 3) return;
                    string method = parts[0];

                    long rangeStart = -1, rangeEnd = -1;
                    string? h;
                    while ((h = await ReadLineAsync(ns)) != null && h.Length > 0)
                    {
                        int i = h.IndexOf(':');
                        if (i <= 0) continue;
                        if (h[..i].Trim().Equals("Range", StringComparison.OrdinalIgnoreCase)
                            && h[(i + 1)..].Trim().StartsWith("bytes="))
                        {
                            var spec = h[(i + 1)..].Trim()[6..].Split('-');
                            if (long.TryParse(spec[0], out var s)) rangeStart = s;
                            if (spec.Length > 1 && long.TryParse(spec[1], out var e)) rangeEnd = e;
                        }
                    }

                    long total = _data.Length;
                    // ignoreRange：模拟「不支持 Range 的服务器」——即使带了 Range 头也回 200 全量
                    bool isRange = rangeStart >= 0 && !_ignoreRange;
                    long s0 = isRange ? rangeStart : 0;
                    long e0 = isRange ? (rangeEnd >= 0 ? Math.Min(rangeEnd, total - 1) : total - 1) : total - 1;
                    long len = Math.Max(0, e0 - s0 + 1);

                    var sb = new StringBuilder();
                    sb.Append(isRange ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                    sb.Append("Accept-Ranges: bytes\r\n");
                    sb.Append($"Content-Length: {len}\r\n");
                    if (isRange) sb.Append($"Content-Range: bytes {s0}-{e0}/{total}\r\n");
                    sb.Append("Connection: close\r\n\r\n");
                    await ns.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
                    if (method == "HEAD") return;
                    if (_bps > 0)
                    {
                        const int chunk = 32 * 1024;
                        long sent = 0;
                        while (sent < len)
                        {
                            int n = (int)Math.Min(chunk, len - sent);
                            await ns.WriteAsync(_data.AsMemory((int)(s0 + sent), n));
                            sent += n;
                            await Task.Delay((int)(n / _bps * 1000));
                        }
                    }
                    else
                    {
                        await ns.WriteAsync(_data.AsMemory((int)s0, (int)len));
                    }
                }
            }
            catch
            {
            }
        }

        private static async Task<string?> ReadLineAsync(Stream s)
        {
            var buf = new List<byte>(128);
            var one = new byte[1];
            while (true)
            {
                int r = await s.ReadAsync(one.AsMemory(0, 1));
                if (r == 0) return buf.Count == 0 ? null : Encoding.ASCII.GetString(buf.ToArray());
                if (one[0] == (byte)'\n') return Encoding.ASCII.GetString(buf.ToArray()).TrimEnd('\r');
                buf.Add(one[0]);
                if (buf.Count > 8192) return null;
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
