using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Jichuan.App.Services;

public sealed record VideoProgress(double Percent, long TotalBytes, double SpeedBps, string Eta);

/// <summary>
/// 视频下载引擎：封装 yt-dlp（内嵌组件，首次使用释放到数据目录 tools）。
/// 支持 YouTube / Instagram / Threads / TikTok / X(Twitter) / Bilibili 等站点公开视频。
/// 组件不附带 ffmpeg：YouTube 按渐进式流最高 720p，Instagram/Threads/B 站等单流站点不受限；
/// 仅音频模式输出原始 m4a/webm。下载内容仅供个人备份，请遵守各平台服务条款。
/// </summary>
public static class YtDlpService
{
    static YtDlpService()
    {
        // 格式转换引擎（Core）与视频引擎共用同一个内嵌 ffmpeg
        Jichuan.Core.Media.FormatConverter.FfmpegPathProvider = () =>
        {
            EnsureTool();
            return FfmpegPath;
        };
    }

    public static string ToolPath => Path.Combine(SettingsService.DataDir, "tools", "yt-dlp.exe");
    private static string ToolDir => Path.Combine(SettingsService.DataDir, "tools");

    /// <summary>内嵌 ffmpeg 路径（格式转换 / 视频合并均使用）。</summary>
    public static string FfmpegPath => Path.Combine(ToolDir, "ffmpeg.exe");

    private static readonly Regex VideoHostRegex = new(
        @"(?:^|\.)((youtube\.com)|(youtu\.be)|(instagram\.com)|(threads\.(net|com))|(tiktok\.com)|(twitter\.com)|(x\.com)|(bilibili\.com)|(b23\.tv))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ProgressRegex = new(
        @"\[download\]\s+([\d.]+)%\s+of\s+~?\s*([\d.]+)(KiB|MiB|GiB)(?:.*?at\s+([\d.]+)(KiB|MiB|GiB)/s)?.*?ETA\s+(\d+:\d+(?::\d+)?)",
        RegexOptions.Compiled);

    public static bool IsVideoUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https")) return false;
        return VideoHostRegex.IsMatch(uri.Host);
    }

    /// <summary>首次使用时从程序内嵌资源释放 yt-dlp.exe 与 ffmpeg.exe（视频合并/转音频必需）。</summary>
    public static void EnsureTool()
    {
        if (File.Exists(ToolPath) && File.Exists(Path.Combine(ToolDir, "ffmpeg.exe")))
            return;
        Directory.CreateDirectory(ToolDir);
        Extract("Jichuan.App.Assets.yt-dlp.exe", ToolPath, gunzip: false);
        Extract("Jichuan.App.Assets.ffmpeg.exe.gz", Path.Combine(ToolDir, "ffmpeg.exe"), gunzip: true);
    }

    private static void Extract(string resourceName, string targetPath, bool gunzip)
    {
        var tmp = targetPath + ".tmp";
        using var src = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("内嵌组件缺失: " + resourceName);
        using (var dst = File.Create(tmp))
        {
            if (gunzip)
            {
                using var gz = new System.IO.Compression.GZipStream(src, System.IO.Compression.CompressionMode.Decompress);
                gz.CopyTo(dst);
            }
            else
            {
                src.CopyTo(dst);
            }
        }
        File.Move(tmp, targetPath, overwrite: true);
    }

    public static string? ProxyArg(string proxy)
    {
        proxy = proxy?.Trim() ?? "";
        if (proxy.Length == 0) return null;
        if (!proxy.Contains("://")) proxy = "http://" + proxy;
        return "--proxy \"" + proxy.Replace("\"", "") + "\"";
    }

    /// <summary>探测视频信息（-J 元数据），失败返回 null。</summary>
    public static (string Title, long TotalBytes)? Probe(string url, string proxy)
    {
        try
        {
            EnsureTool();
            var psi = MakePsi($"-J --no-warnings --no-playlist {(ProxyArg(proxy) ?? "")} \"{url}\"");
            using var p = Process.Start(psi)!;
            var json = p.StandardOutput.ReadToEnd();
            p.WaitForExit(30000);
            var m = Regex.Match(json, "\"title\":\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) return null;
            var title = Regex.Unescape(m.Groups[1].Value);
            long total = 0;
            var fm = Regex.Match(json, "\"filesize_approx\":\\s*(\\d+)");
            if (fm.Success) total = long.Parse(fm.Groups[1].Value);
            return (title, total);
        }
        catch { return null; }
    }

    /// <summary>
    /// 启动视频下载进程。quality: best(≤720p) / 480 / audio。
    /// 进度经 onProgress 回调；返回进程对象供取消；完成与否由调用方 WaitForExit 判断。
    /// </summary>
    public static Process StartDownload(string url, string dir, string quality, string proxy,
        string template, Action<VideoProgress> onProgress)
    {
        EnsureTool();
        Directory.CreateDirectory(dir);
        var format = quality switch
        {
            "audio" => "-f bestaudio/best -x --audio-format m4a",
            "480" => "-f \"bv*[height<=480]+ba/b[height<=480]/b\" --merge-output-format \"mp4/mkv\"",
            "best" => "-f \"bv*[height<=720]+ba/b[height<=720]/b\" --merge-output-format \"mp4/mkv\"",
            "1080" => "-f \"bv*[height<=1080]+ba/b[height<=1080]/b\" --merge-output-format \"mp4/mkv\"",
            // 原画质：站点提供的最高规格（视频+音频合并，编码不兼容 mp4 时自动落 mkv）
            _ => "-f \"bv*+ba/b\" --merge-output-format \"mp4/mkv\""
        };
        var args = $"{format} --ffmpeg-location \"{ToolDir}\" --newline --no-warnings --no-playlist --no-mtime " +
                   $"{(ProxyArg(proxy) ?? "")} -o \"{template}\" \"{url}\"";
        var psi = MakePsi(args);
        psi.RedirectStandardError = true;
        var p = Process.Start(psi)!;

        var stderrTail = new System.Text.StringBuilder();
        _stderrTails[p] = stderrTail;
        p.Exited += (_, _) => _stderrTails.TryRemove(p, out _);
        p.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (stderrTail)
            {
                stderrTail.AppendLine(e.Data);
                if (stderrTail.Length > 4000) stderrTail.Remove(0, stderrTail.Length - 4000);
            }
        };
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            var m = ProgressRegex.Match(e.Data);
            if (m.Success)
            {
                double pct = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                long total = ParseSize(m.Groups[2].Value, m.Groups[3].Value);
                double speed = m.Groups[4].Success ? ParseSize(m.Groups[4].Value, m.Groups[5].Value) : 0;
                onProgress(new VideoProgress(pct, total, speed, m.Groups[6].Value));
            }
        };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    public static ProcessStartInfo MakePsi(string args) => new()
    {
        FileName = ToolPath,
        Arguments = args,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        StandardOutputEncoding = System.Text.Encoding.UTF8
    };

    /// <summary>
    /// 批量转 GIF：把任务产出的媒体文件逐个转成 .gif（保持传入顺序，即下载顺序）。
    /// 转换成功的源视频会被删除；失败则保留源视频。返回仍存在的产物列表与失败数。
    /// 一条链接含多个动图时（如 X 多图帖），全部转换，数量与顺序和源一致。
    /// </summary>
    public static (List<string> Products, int Failed) ConvertAllToGif(
        IReadOnlyList<string> files, Action<int, int>? progress = null)
    {
        var products = new List<string>(files);
        int failed = 0;
        var sources = files
            .Where(f => File.Exists(f) &&
                        !Path.GetExtension(f).Equals(".gif", StringComparison.OrdinalIgnoreCase))
            .ToList();
        for (int i = 0; i < sources.Count; i++)
        {
            progress?.Invoke(i + 1, sources.Count);
            var gif = ConvertToGif(sources[i]);
            if (gif != null)
            {
                try { File.Delete(sources[i]); } catch { }
                products[products.IndexOf(sources[i])] = gif;
            }
            else
            {
                failed++;
            }
        }
        return (products, failed);
    }

    /// <summary>
    /// 用内嵌 ffmpeg 把已下载的短视频转成 GIF（调色板两步法，12fps / 480px 宽）。
    /// 成功返回 .gif 路径；失败返回 null（调用方保留原视频文件）。
    /// </summary>
    public static string? ConvertToGif(string input)
    {
        try
        {
            EnsureTool();
            var output = Path.ChangeExtension(input, ".gif");
            if (File.Exists(output)) File.Delete(output);
            var args = "-y -i \"" + input + "\" " +
                       "-vf \"fps=12,scale=480:-1:flags=lanczos,split[a][b];[a]palettegen[p];[b][p]paletteuse\" " +
                       "-loop 0 \"" + output + "\"";
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(ToolDir, "ffmpeg.exe"),
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            using var p = Process.Start(psi)!;
            p.StandardError.ReadToEnd();
            p.WaitForExit(10 * 60 * 1000);
            return p.ExitCode == 0 && File.Exists(output) && new FileInfo(output).Length > 0
                ? output : null;
        }
        catch { return null; }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Process, System.Text.StringBuilder> _stderrTails = new();

    /// <summary>进程结束后取 stderr 尾部（用于出错提示）。</summary>
    public static string GetStderrTail(Process p)
    {
        return _stderrTails.TryGetValue(p, out var sb) ? sb.ToString().Trim() : "";
    }

    private static long ParseSize(string num, string unit)
    {
        double v = double.Parse(num, System.Globalization.CultureInfo.InvariantCulture);
        return unit switch
        {
            "GiB" => (long)(v * 1073741824),
            "MiB" => (long)(v * 1048576),
            _ => (long)(v * 1024)
        };
    }
}
