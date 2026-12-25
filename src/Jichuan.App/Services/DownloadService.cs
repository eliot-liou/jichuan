using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Jichuan.Core.Bt;
using Jichuan.Core.Media;
using Jichuan.Core.Http;
using Jichuan.Core.Transfer;

namespace Jichuan.App.Services;

/// <summary>下载任务服务：统一管理 HTTP 多线程下载与 BT/磁力任务。</summary>
public sealed class DownloadService
{
    private readonly HttpClient _http = Probe.CreateHttpClient();
    private readonly AppSettings _settings;
    public ObservableCollection<TaskViewModel> Tasks { get; } = new();

    /// <summary>任务结束（已完成/出错）通知，参数 (任务, 是否成功)。供托盘通知等使用。</summary>
    public event Action<TaskViewModel, bool>? TaskEnded;

    /// <summary>启动恢复历史任务期间抑制通知，避免旧任务重放"已完成"提醒。</summary>
    private bool _suppressNotify;

    public DownloadService(AppSettings settings)
    {
        _settings = settings;
        // 任务增删时挂接状态监视（Restore 走 Tasks.Add，同样被覆盖）
        Tasks.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
                foreach (TaskViewModel vm in e.NewItems!) WatchTask(vm);
        };
    }

    private void WatchTask(TaskViewModel vm)
    {
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TaskViewModel.StatusText) || _suppressNotify) return;
            if (vm.StatusText == "已完成") TaskEnded?.Invoke(vm, true);
            else if (vm.StatusText == "出错") TaskEnded?.Invoke(vm, false);
        };
    }

    public void AddPlainUrl(string url, string? saveDir = null, int? threads = null, string? convertTo = null)
    {
        var vm = new TaskViewModel
        {
            Kind = TaskKind.Http,
            Url = url.Trim(),
            SaveDir = saveDir ?? _settings.DownloadDir,
            Threads = threads ?? _settings.DefaultThreads,
            Name = FileNameUtil.FromUrl(url.Trim()),
            ConvertTo = convertTo
        };
        Tasks.Add(vm);
        SaveTasks();
        StartHttp(vm);
    }

    public void AddMagnet(string magnet, string? saveDir = null)
    {
        var vm = new TaskViewModel
        {
            Kind = TaskKind.Bt,
            Url = magnet.Trim(),
            SaveDir = saveDir ?? _settings.DownloadDir,
            Name = "磁力任务（获取元数据中…）"
        };
        Tasks.Add(vm);
        SaveTasks();
        StartBt(vm);
    }

    /// <summary>种子文件（.torrent）。</summary>
    public void AddTorrent(byte[] torrentBytes, string fileName, string? saveDir = null)
    {
        var vm = new TaskViewModel
        {
            Kind = TaskKind.Bt,
            Url = fileName,
            SaveDir = saveDir ?? _settings.DownloadDir,
            Name = fileName
        };
        vm.TorrentBytes = torrentBytes;
        Tasks.Add(vm);
        SaveTasks();
        StartBt(vm);
    }

    /// <summary>网盘直链：带请求头（Cookie/UA）加入下载队列。</summary>
    public void AddUrlWithHeaders(string url, IDictionary<string, string> headers, string fileName, string? saveDir = null)
    {
        var vm = new TaskViewModel
        {
            Kind = TaskKind.Http,
            Url = url,
            SaveDir = saveDir ?? _settings.DownloadDir,
            Threads = _settings.DefaultThreads,
            Name = FileNameUtil.Sanitize(fileName)
        };
        vm.Job = new DownloadJob
        {
            Url = url,
            SavePath = Path.Combine(vm.SaveDir, vm.Name),
            Threads = vm.Threads
        };
        foreach (var kv in headers) vm.Job.Headers[kv.Key] = kv.Value;
        Tasks.Add(vm);
        SaveTasks();
        StartHttp(vm);
    }

    /// <summary>
    /// X 媒体直链任务：指定文件名与画质。quality = "gif" 时下载完成后自动转成 .gif。
    /// convertTo 不为空时下载完成后按该格式转换（如 "mp3"、"webp"）。
    /// </summary>
    public void AddUrlWithQuality(string url, string dir, int threads, string? quality, string fileName,
        string? convertTo = null)
    {
        var vm = new TaskViewModel
        {
            Kind = TaskKind.Http,
            Url = url,
            SaveDir = dir,
            Threads = threads,
            Name = FileNameUtil.Sanitize(fileName),
            Quality = quality,
            ConvertTo = convertTo,
            StatusText = "下载中"
        };
        vm.Job = new DownloadJob
        {
            Url = url,
            SavePath = Path.Combine(vm.SaveDir, vm.Name),
            Threads = vm.Threads
        };
        Tasks.Add(vm);
        SaveTasks();
        StartHttp(vm);
    }

    /// <summary>
    /// 本地传输任务：注册进任务列表（主界面实时显示进度/速度/剩余时间），后台运行引擎。
    /// 窗口关闭不影响传输继续。
    /// </summary>
    public TaskViewModel StartTransferTask(TransferJob job, string displayName, string srcDisplay)
    {
        var vm = new TaskViewModel
        {
            Kind = TaskKind.Transfer,
            Url = srcDisplay,
            SaveDir = job.DestRoot,
            Name = displayName,
            Threads = job.Items.Count,
            Src = srcDisplay,
            Dst = job.DestRoot,
            FileCount = job.Items.Count,
            TotalBytes = job.TotalBytes,
            StatusText = "传输中"
        };
        Tasks.Add(vm);
        SaveTasks();

        var progress = new Progress<TransferProgress>(vm.ApplyTransferProgress);
        var engine = new TransferEngine();
        _ = Task.Run(async () =>
        {
            var status = await engine.RunAsync(job, progress, CancellationToken.None);
            vm.FinishTransfer(status, job.Error);
            SaveTasks();
        });
        return vm;
    }

    // ── 视频任务（yt-dlp 引擎） ──

    public TaskViewModel AddVideoTask(string url, string dir, string quality, string? convertTo = null)
    {
        var vm = new TaskViewModel
        {
            Kind = TaskKind.Video,
            Url = url,
            SaveDir = dir,
            Quality = quality,
            ConvertTo = convertTo,
            // 初始名：元数据失败时通知/列表也不至于显示空名
            Name = "视频任务（获取信息中…）",
            StatusText = "获取元数据中"
        };
        Tasks.Add(vm);
        SaveTasks();
        StartVideo(vm);
        return vm;
    }

    private void StartVideo(TaskViewModel vm)
    {
        var cts = new CancellationTokenSource();
        vm.Cts = cts;
        vm.Error = null;
        vm.StatusText = "获取元数据中";

        _ = Task.Run(async () =>
        {
            try
            {
                var probe = YtDlpService.Probe(vm.Url, ProxyService.GetEffective());
                if (probe != null)
                {
                    if (vm.DownloadedBytes == 0) vm.TotalBytes = probe.Value.TotalBytes;
                    vm.Name = probe.Value.Title.Length > 80 ? probe.Value.Title[..80] : probe.Value.Title;
                }

                var started = DateTime.Now;
                var template = Path.Combine(vm.SaveDir, "%(title).100s.%(ext)s");
                var proc = YtDlpService.StartDownload(vm.Url, vm.SaveDir, vm.Quality,
                    ProxyService.GetEffective(), template,
                    vp => vm.ApplyVideoProgress(vp));
                vm.VideoProc = proc;
                vm.StatusText = "下载中";

                // 取消监视：暂停时杀进程，yt-dlp 保留 .part 下次续传
                using (cts.Token.Register(() =>
                {
                    try { proc.Kill(true); } catch { }
                    vm.VideoProc = null;
                    vm.StatusText = "已暂停";
                    vm.SpeedBps = 0;
                    SaveTasks();
                }))
                {
                    await proc.WaitForExitAsync(CancellationToken.None);
                }
                vm.VideoProc = null;
                if (cts.IsCancellationRequested) return;

                if (proc.ExitCode == 0)
                {
                    // 任务期间产出的全部媒体文件，按时间升序 = 与源内容顺序一致
                    var files = FindNewMediaList(vm.SaveDir, started);

                    // 画质=GIF 动图：X/推特等平台的"GIF"实为 mp4 视频，下载后全部转成 .gif
                    // 一条链接可能含多个动图（如 X 多图帖），必须逐个转换，数量顺序与源一致
                    if (files.Count > 0 && vm.Quality == "gif")
                    {
                        vm.StatusText = "转换 GIF 中";
                        vm.SpeedBps = 0;
                        var (products, failed) = YtDlpService.ConvertAllToGif(files,
                            (i, n) => vm.StatusText = n > 1 ? $"转换 GIF 中 ({i}/{n})" : "转换 GIF 中");
                        files = products.Where(File.Exists).ToList();
                        if (failed > 0) vm.Error = $"{failed} 个文件 GIF 转换失败，已保留视频";
                    }

                    // 下载后转格式（convertTo：mp3/webp/mp4…）：逐个文件转换
                    if (files.Count > 0 && !string.IsNullOrEmpty(vm.ConvertTo) && vm.Quality != "gif")
                    {
                        vm.StatusText = "转换格式中";
                        vm.SpeedBps = 0;
                        var converted = new List<string>();
                        foreach (var f in files)
                        {
                            var res = await ConvertAsync(f, vm.ConvertTo!, vm.SaveDir);
                            if (res.Success && res.OutputPath != null) converted.Add(res.OutputPath);
                            else
                            {
                                converted.Add(f);
                                vm.Error = res.Error;
                            }
                        }
                        files = converted;
                    }

                    if (files.Count > 0)
                    {
                        vm.Name = files.Count == 1
                            ? Path.GetFileName(files[0])
                            : $"{Path.GetFileName(files[0])} 等 {files.Count} 个文件";
                        try
                        {
                            vm.TotalBytes = files.Sum(p => new FileInfo(p).Length);
                            vm.DownloadedBytes = vm.TotalBytes;
                        }
                        catch { }
                    }
                    vm.StatusText = "已完成";
                    vm.SpeedBps = 0;
                }
                else
                {
                    var tail = YtDlpService.GetStderrTail(proc);
                    // 取 stderr 最后一行非空内容作为原因
                    var lastLine = tail.Split('\n')
                        .Select(l => l.Trim())
                        .LastOrDefault(l => l.Length > 0) ?? "";
                    string reason;
                    if (lastLine.Length > 0)
                        reason = lastLine;
                    else
                        reason = proc.ExitCode switch
                        {
                            1 => "视频引擎错误码 1：常见原因是网络不通、代理未生效或链接失效；请检查代理后点「重试」",
                            2 => "视频引擎错误码 2：链接格式不受支持",
                            101 => "视频引擎错误码 101：视频被平台限制（需登录/年龄/地区限制）",
                            _ => "视频引擎返回错误码 " + proc.ExitCode
                        };
                    vm.Error = reason.Length > 200 ? reason[..200] : reason;
                    // 先赋 Error 再改状态：StatusText 变化会立刻触发失败通知，避免通知里读不到原因
                    vm.StatusText = "出错";
                }
                SaveTasks();
            }
            catch (Exception ex)
            {
                vm.Error = string.IsNullOrWhiteSpace(ex.Message) ? "视频引擎异常退出" : ex.Message;
                vm.StatusText = "出错";
                SaveTasks();
            }
        });
    }

    /// <summary>任务开始 after 之后产出的全部媒体文件，按时间升序（与下载/源内容顺序一致）。</summary>
    private static List<string> FindNewMediaList(string dir, DateTime after)
    {
        try
        {
            return new DirectoryInfo(dir).GetFiles()
                .Where(f => f.LastWriteTime >= after &&
                            f.Extension is ".mp4" or ".webm" or ".m4a" or ".mkv" or ".mp3")
                .OrderBy(f => f.LastWriteTime)
                .Select(f => f.FullName)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    public void SaveTasks()
    {
        try
        {
            var records = Tasks.Select(vm => new TaskRecord
            {
                Kind = vm.Kind.ToString(),
                Url = vm.Kind == TaskKind.Transfer ? vm.Src : vm.Url,
                SaveDir = vm.Kind == TaskKind.Transfer ? vm.Dst : vm.SaveDir,
                Name = vm.Name,
                Threads = vm.Kind == TaskKind.Transfer ? vm.FileCount : vm.Threads,
                Headers = vm.Job?.Headers ?? new Dictionary<string, string>(),
                TotalBytes = vm.TotalBytes,
                Downloaded = vm.DownloadedBytes,
                StatusText = vm.StatusText,
                Error = vm.Error,
                TorrentBase64 = vm.TorrentBytes != null ? Convert.ToBase64String(vm.TorrentBytes) : null,
                Quality = vm.Quality,
                ConvertTo = vm.ConvertTo
            }).ToList();
            TaskStore.Save(records);
        }
        catch
        {
        }
    }

    /// <summary>启动时恢复任务列表：未完成的任务从边车续传，已完成的任务保持完成状态。</summary>
    public void Restore()
    {
        _suppressNotify = true;
        try
        {
            foreach (var record in TaskStore.Load())
            {
                try
                {
                    RestoreOne(record);
                }
                catch
                {
                }
            }
        }
        finally
        {
            _suppressNotify = false;
        }
    }

    private void RestoreOne(TaskRecord r)
    {
        if (r.Kind == "Transfer")
        {
            // 传输任务不续跑：按最后状态静态恢复（已完成/已暂停）
            var vm = new TaskViewModel
            {
                Kind = TaskKind.Transfer,
                Url = r.Url,
                SaveDir = r.SaveDir,
                Name = r.Name,
                Src = r.Url,
                Dst = r.SaveDir,
                FileCount = r.Threads,
                Threads = r.Threads
            };
            vm.TotalBytes = r.TotalBytes;
            vm.DownloadedBytes = r.TotalBytes > 0 ? Math.Min(r.Downloaded, r.TotalBytes) : r.Downloaded;
            vm.StatusText = r.StatusText == "已完成" ? "已完成" : "已暂停";
            Tasks.Add(vm);
            return;
        }

        if (r.Kind == "Video")
        {
            // 视频任务静态恢复：未完成的保持已暂停，yt-dlp 靠 .part 文件续传
            var vm = new TaskViewModel
            {
                Kind = TaskKind.Video,
                Url = r.Url,
                SaveDir = r.SaveDir,
                Quality = r.Quality ?? "best",
                ConvertTo = r.ConvertTo,
                Name = r.Name
            };
            vm.TotalBytes = r.TotalBytes;
            vm.DownloadedBytes = r.TotalBytes > 0 ? Math.Min(r.Downloaded, r.TotalBytes) : r.Downloaded;
            vm.StatusText = r.StatusText == "已完成" ? "已完成" : "已暂停";
            Tasks.Add(vm);
            return;
        }

        if (r.Kind == "Bt")
        {
            var vm = new TaskViewModel
            {
                Kind = TaskKind.Bt,
                Url = r.Url,
                SaveDir = r.SaveDir,
                Name = r.Name
            };
            if (!string.IsNullOrEmpty(r.TorrentBase64))
                vm.TorrentBytes = Convert.FromBase64String(r.TorrentBase64);
            vm.TotalBytes = r.TotalBytes;
            vm.DownloadedBytes = r.TotalBytes > 0 ? Math.Min(r.Downloaded, r.TotalBytes) : r.Downloaded;
            vm.StatusText = r.StatusText == "已完成" ? "已完成" : "已暂停";
            Tasks.Add(vm);
            return;
        }

        var job = new DownloadJob
        {
            Url = r.Url,
            SavePath = Path.Combine(r.SaveDir, r.Name),
            Threads = r.Threads
        };
        foreach (var kv in r.Headers) job.Headers[kv.Key] = kv.Value;

        if (r.StatusText != "已完成" && File.Exists(job.SidecarPath))
        {
            var loaded = DownloadJob.Load(job.SidecarPath);
            if (loaded != null)
            {
                if (string.IsNullOrEmpty(loaded.SavePath))
                    loaded.SavePath = job.SavePath;
                job = loaded;
            }
        }

        var vm2 = new TaskViewModel
        {
            Kind = TaskKind.Http,
            Url = job.Url,
            SaveDir = r.SaveDir,
            Threads = job.Threads,
            Name = Path.GetFileName(job.SavePath),
            ConvertTo = r.ConvertTo
        };
        vm2.Job = job;
        vm2.TotalBytes = job.TotalBytes > 0 ? job.TotalBytes : r.TotalBytes;
        vm2.Quality = r.Quality;
        if (r.StatusText == "已完成")
        {
            vm2.StatusText = "已完成";
            vm2.DownloadedBytes = vm2.TotalBytes;
        }
        else if (r.StatusText == "出错")
        {
            // 出错任务保持出错状态与原因（"下载失败"分类可见）
            vm2.StatusText = "出错";
            vm2.Error = r.Error ?? job.Error;
            vm2.DownloadedBytes = job.Downloaded > 0 ? job.Downloaded : r.Downloaded;
        }
        else
        {
            vm2.StatusText = "已暂停";
            vm2.DownloadedBytes = job.Downloaded > 0 ? job.Downloaded : r.Downloaded;
        }
        Tasks.Add(vm2);
    }

    public void TogglePause(TaskViewModel vm)
    {
        // 出错任务：点击「开始」= 重试（沿用各自引擎的续传能力）
        if (vm.StatusText == "出错")
        {
            switch (vm.Kind)
            {
                case TaskKind.Http:
                    StartHttp(vm, resume: true);
                    break;
                case TaskKind.Bt:
                    StartBt(vm, resume: true);
                    break;
                case TaskKind.Video:
                    StartVideo(vm);
                    break;
            }
            SaveTasks();
            return;
        }

        if (vm.IsPaused)
        {
            switch (vm.Kind)
            {
                case TaskKind.Http:
                    StartHttp(vm, resume: true);
                    break;
                case TaskKind.Bt:
                    StartBt(vm, resume: true);
                    break;
                case TaskKind.Video:
                    StartVideo(vm);
                    break;
                // Transfer：无暂停语义，忽略
            }
        }
        else
        {
            vm.Cts?.Cancel();
            vm.StatusText = "已暂停";
            vm.SpeedBps = 0;
        }
        SaveTasks();
    }

    public void Remove(TaskViewModel vm, bool deleteFile = false)
    {
        try { vm.Cts?.Cancel(); } catch { }
        try { vm.BtEngine?.DisposeAsync(); } catch { }
        Tasks.Remove(vm);
        SaveTasks();
        if (deleteFile && vm.Kind == TaskKind.Http)
        {
            try
            {
                var path = Path.Combine(vm.SaveDir, vm.Name);
                if (File.Exists(path)) File.Delete(path);
                if (File.Exists(path + ".jcs")) File.Delete(path + ".jcs");
            }
            catch
            {
            }
        }
    }

    public void PauseAll()
    {
        foreach (var t in Tasks.Where(t => !t.IsPaused && t.StatusText is "下载中" or "获取元数据中" or "等待中"))
            TogglePause(t);
    }

    public void ResumeAll()
    {
        foreach (var t in Tasks.Where(t =>
                     (t.IsPaused || t.StatusText == "出错") && t.StatusText != "已完成"))
            TogglePause(t);
    }

    public void OpenFolder(TaskViewModel vm)
    {
        var dir = vm.SaveDir;
        var file = vm.Job?.SavePath;

        try
        {
            // 目录没了（整个被移动/删除）
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                WarnMissing(dir, "任务目录不存在（可能已被移动或删除）");
                return;
            }

            // 已知目标文件：存在 → 定位高亮；不在 → 提示已移动/删除
            if (!string.IsNullOrEmpty(file))
            {
                if (File.Exists(file))
                {
                    try { Process.Start("explorer.exe", $"/select,\"{file}\""); return; } catch { }
                }
                else
                {
                    WarnMissing(file, "文件已被移动或删除");
                    return;
                }
            }

            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Process.Start("explorer.exe", $"\"{dir}\"");
        }
        catch { }
    }

    /// <summary>目标缺失提示：用户确认后打开其所在的上层文件夹。</summary>
    private static void WarnMissing(string missingPath, string reason)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(missingPath)) ?? missingPath;
        var go = MessageBox.Show(
            $"{reason}：\n{missingPath}\n\n是否打开它所在的上层文件夹？",
            "妙妙小工具", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (go != MessageBoxResult.OK) return;
        try
        {
            if (Directory.Exists(parent))
                Process.Start("explorer.exe", $"\"{parent}\"");
        }
        catch { }
    }

    /// <summary>
    /// 按代理配置创建下载用 HttpClient。
    /// 代理行为显式：空 = 真正直连（不继承系统/环境代理）；非空 = 绑定该代理。
    /// </summary>
    private static HttpClient CreateHttpClient(string proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy)) return Probe.CreateHttpClient();
        var p = Probe.NormalizeProxy(proxy);
        var handler = new HttpClientHandler
        {
            Proxy = new WebProxy(p),
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        // 长下载不限时改为每请求 5 分钟上限：代理失效时探测/请求不会无限挂起
        return new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
    }

    private async void StartHttp(TaskViewModel vm, bool resume = false)
    {
        var cts = new CancellationTokenSource();
        vm.Cts = cts;
        vm.Error = null;

        var job = vm.Job ?? new DownloadJob
        {
            Url = vm.Url,
            SavePath = Path.Combine(vm.SaveDir, vm.Name),
            Threads = vm.Threads
        };
        vm.Job = job;

        var progress = new Progress<DownloadProgress>(vm.ApplyProgress);
        // X 媒体 CDN（twimg.com）境内被墙：其直链走生效代理；普通直链保持直连
        var proxyUrl = XMediaResolver.NeedsProxyFor(job.Url) ? ProxyService.GetEffective() : "";
        using var client = CreateHttpClient(proxyUrl);
        try
        {
            var engine = new SegmentedDownloader(client, new DownloadOptions
            {
                Threads = vm.Threads,
                BufferSize = 64 * 1024,
                ProgressIntervalMs = 150,
                GlobalRateLimitBps = Math.Max(0, App.Settings.SpeedLimitMB) * 1024L * 1024L
            });
            var status = await engine.RunAsync(job, progress, cts.Token);
            // 先赋 Error 再上报状态：出错状态会立刻触发失败通知
            vm.Error = job.Error;
            vm.ApplyProgress(new DownloadProgress
            {
                Downloaded = job.Downloaded,
                Total = Math.Max(job.TotalBytes, job.Downloaded),
                SpeedBps = 0,
                Status = status
            });
            if (status == DownloadStatus.Completed && string.IsNullOrEmpty(vm.Name))
                vm.Name = Path.GetFileName(job.SavePath);
            if (status == DownloadStatus.Completed)
            {
                vm.SpeedBps = 0;
                // 下载完成后按需转格式（convertTo：mp3/webp/gif…）
                if (!string.IsNullOrEmpty(vm.ConvertTo))
                {
                    vm.StatusText = "转换格式中";
                    var res = await ConvertAsync(job.SavePath, vm.ConvertTo!, vm.SaveDir);
                    if (res.Success)
                    {
                        vm.Name = Path.GetFileName(res.OutputPath!);
                        if (vm.Job != null) vm.Job.SavePath = res.OutputPath!;
                        try
                        {
                            vm.TotalBytes = new FileInfo(res.OutputPath!).Length;
                            vm.DownloadedBytes = vm.TotalBytes;
                        }
                        catch { }
                    }
                    else
                    {
                        vm.Error = res.Error;
                    }
                }
                // 完成后计算 SHA-256（与疾传 Electron 版一致，详情页展示）
                vm.Sha256 = "计算中…";
                var hashPath = job.SavePath;
                _ = Task.Run(() =>
                {
                    try
                    {
                        using var fs = File.OpenRead(hashPath);
                        using var sha = System.Security.Cryptography.SHA256.Create();
                        var hash = Convert.ToHexString(sha.ComputeHash(fs));
                        vm.Sha256 = hash;
                    }
                    catch { vm.Sha256 = null; }
                });
            }
            vm.Error = job.Error;
        }
        catch (Exception ex)
        {
            vm.Error = ex.Message;
            vm.StatusText = "出错";
        }
    }

    /// <summary>
    /// 下载完成后按目标格式键转换文件（mp3/webp/gif…）。
    /// 目标格式与源类型不兼容时（如图片→mp3）返回失败并保留原文件。
    /// </summary>
    private static async Task<ConvertResult> ConvertAsync(string sourcePath, string targetKey, string outputDir)
    {
        try
        {
            if (!File.Exists(sourcePath))
                return new ConvertResult(false, null, "文件不存在，无法转换：" + sourcePath);

            var srcKind = FormatConverter.KindOf(sourcePath);
            var target = FormatConverter.Targets.FirstOrDefault(t => t.Key == targetKey);
            if (target == null)
                return new ConvertResult(false, null, "未知的转换目标格式：" + targetKey);
            if (srcKind == null)
                return new ConvertResult(false, null, "无法识别源文件类型，不支持转换：" + Path.GetExtension(sourcePath));
            if (!FormatConverter.TargetsFor(srcKind.Value).Any(t => t.Key == targetKey))
                return new ConvertResult(false, null,
                    $"不支持从{srcKind.Value switch { MediaKind.Image => "图片", MediaKind.Animated => "动图", MediaKind.Video => "视频", _ => "音频" }}转换为 {target.Label}");

            var res = await FormatConverter.ConvertAsync(sourcePath, target, outputDir,
                FormatConverter.Presets[1].Options);
            return res;
        }
        catch (Exception ex)
        {
            return new ConvertResult(false, null, ex.Message);
        }
    }

    private async void StartBt(TaskViewModel vm, bool resume = false)
    {
        var cts = new CancellationTokenSource();
        vm.Cts = cts;
        vm.Error = null;

        if (vm.BtEngine == null)
        {
            vm.BtEngine = new BtEngine(new BtOptions());
            if (vm.TorrentBytes != null)
            {
                vm.BtEngine.LoadTorrent(vm.TorrentBytes);
                if (vm.BtEngine.Torrent != null)
                    vm.Name = vm.BtEngine.Torrent.Name;
            }
            else
            {
                vm.BtEngine.LoadMagnet(vm.Url);
            }
        }

        var dir = Path.Combine(vm.SaveDir, "BT");
        var progress = new Progress<BtProgress>(p => vm.ApplyBtProgress(p, vm.BtEngine));
        try
        {
            var state = await vm.BtEngine.RunAsync(dir, progress, cts.Token);
            if (!string.IsNullOrEmpty(vm.BtEngine.Error))
                vm.Error = vm.BtEngine.Error;
            else if (state == BtState.Error)
                vm.Error = "BT 下载失败（引擎未提供详细信息）";
            vm.StatusText = state switch
            {
                BtState.Completed => "已完成",
                BtState.Paused => "已暂停",
                BtState.Error => "出错",
                _ => vm.StatusText
            };
            vm.SpeedBps = 0;
        }
        catch (Exception ex)
        {
            vm.Error = string.IsNullOrWhiteSpace(ex.Message) ? "BT 任务异常退出" : ex.Message;
            vm.StatusText = "出错";
        }
    }
}

