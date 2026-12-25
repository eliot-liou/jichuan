using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Jichuan.Core.Media;

/// <summary>媒体大类：决定可选的目标格式集合（借鉴 Filee 的「按文件类型给格式」模型）。</summary>
public enum MediaKind
{
    /// <summary>静态图片（PNG/JPG/WEBP…）。</summary>
    Image,
    /// <summary>动图（GIF/APNG）：既能出静态图，也能转视频/音频。</summary>
    Animated,
    /// <summary>视频。</summary>
    Video,
    /// <summary>音频。</summary>
    Audio
}

/// <summary>一个转换目标格式（输出扩展名 + ffmpeg 参数生成器 + 可选滤镜链）。</summary>
public sealed record ConvertTarget(
    string Key,
    string Label,
    MediaKind Kind,
    string Ext,
    string Description,
    Func<ConvertOptions, string[]> Args,
    Func<ConvertOptions, string?>? Filter = null,
    /// <summary>按「源类型」给出滤镜（静态图片只有 1 帧，滤镜需要区别处理）。</summary>
    Func<ConvertOptions, MediaKind?, string?>? FilterBySource = null);

/// <summary>转换参数：画质、分辨率、帧率、码率（对应 Filee 的 preset 概念）。</summary>
public sealed class ConvertOptions
{
    /// <summary>最长边限制（像素），0 = 保持原始。</summary>
    public int MaxWidth { get; set; }
    /// <summary>高度限制（像素），0 = 保持原始。</summary>
    public int MaxHeight { get; set; }
    /// <summary>视频帧率，0 = 保持原始。</summary>
    public int Fps { get; set; }
    /// <summary>画质（x264 CRF 越小越好；图像按 CRF 换算 -q:v）。</summary>
    public int Crf { get; set; } = 23;
    /// <summary>音频码率（kbps）。</summary>
    public int AudioBitrateKbps { get; set; } = 192;
    /// <summary>是否保留音频轨（视频转视频时）。</summary>
    public bool KeepAudio { get; set; } = true;

    public ConvertOptions Clone() => new()
    {
        MaxWidth = MaxWidth,
        MaxHeight = MaxHeight,
        Fps = Fps,
        Crf = Crf,
        AudioBitrateKbps = AudioBitrateKbps,
        KeepAudio = KeepAudio
    };
}

/// <summary>画质预设档位（UI 下拉）。</summary>
public sealed record QualityPreset(string Label, ConvertOptions Options);

/// <summary>媒体探测结果。</summary>
public sealed record MediaInfo(
    MediaKind Kind,
    double DurationSeconds,
    int Width,
    int Height,
    bool HasAudio);

/// <summary>转换结果。</summary>
public sealed record ConvertResult(bool Success, string? OutputPath, string? Error);

/// <summary>
/// 格式转换引擎：基于内嵌 ffmpeg，离线完成 图片 / 视频 / 音频 互转。
/// 目标格式目录参照 Filee（263 种格式的思路）：按输入类型只给出「说得通」的目标集合，
/// 并提供画质预设、分辨率、帧率、码率等参数（对应 Filee 的 preset 概念）。
/// </summary>
public static class FormatConverter
{
    // ── 目标格式目录 ──────────────────────────────────────────────
    private static ConvertTarget ImageTarget(string key, string label, string ext, string desc,
        Func<ConvertOptions, string[]> args, Func<ConvertOptions, string?>? filter = null) =>
        new(key, label, MediaKind.Image, ext, desc, args, filter);

    private static ConvertTarget VideoTarget(string key, string label, string ext, string desc,
        Func<ConvertOptions, string[]> args, Func<ConvertOptions, string?>? filter = null,
        Func<ConvertOptions, MediaKind?, string?>? filterBySource = null) =>
        new(key, label, MediaKind.Video, ext, desc, args, filter, filterBySource);

    private static ConvertTarget AudioTarget(string key, string label, string ext, string desc,
        Func<ConvertOptions, string[]> args) =>
        new(key, label, MediaKind.Audio, ext, desc, args);

    /// <summary>全部目标格式。</summary>
    public static readonly IReadOnlyList<ConvertTarget> Targets = new List<ConvertTarget>
    {
        // ── 图像 ──
        ImageTarget("png", "PNG", ".png", "无损位图，支持透明通道",
            o => new[] { "-frames:v", "1", "-c:v", "png", "-compression_level", "6" }),
        ImageTarget("jpg", "JPG", ".jpg", "通用有损位图",
            o => new[] { "-frames:v", "1", "-c:v", "mjpeg", "-q:v", JpegQ(o.Crf).ToString() }),
        ImageTarget("webp", "WEBP", ".webp", "现代压缩格式，体积小",
            o => new[] { "-frames:v", "1", "-c:v", "libwebp", "-q:v", WebpQ(o.Crf).ToString() }),
        ImageTarget("bmp", "BMP", ".bmp", "未压缩位图",
            o => new[] { "-frames:v", "1", "-c:v", "bmp" }),
        ImageTarget("tiff", "TIFF", ".tiff", "印刷用位图，无损",
            o => new[] { "-frames:v", "1", "-c:v", "tiff", "-compression_algo", "lzw" }),
        ImageTarget("qoi", "QOI", ".qoi", "极简无损位图",
            o => new[] { "-frames:v", "1", "-c:v", "qoi" }),
        ImageTarget("avif", "AVIF", ".avif", "新一代压缩图像",
            o => new[] { "-frames:v", "1", "-c:v", "libaom-av1", "-crf", Math.Max(0, o.Crf - 5).ToString(), "-still-picture", "1", "-cpu-used", "8" }),
        ImageTarget("ico", "ICO", ".ico", "Windows 图标（最大 256×256）",
            o => new[] { "-frames:v", "1", "-c:v", "png", "-pix_fmt", "rgba", "-f", "ico" },
            // ICO 封装器硬性限制 256×256，超出会直接失败，这里强制等比缩到范围内
            o =>
            {
                var w = o.MaxWidth > 0 ? Math.Min(o.MaxWidth, 256) : 256;
                var h = o.MaxHeight > 0 ? Math.Min(o.MaxHeight, 256) : 256;
                return $"scale={w}:{h}:force_original_aspect_ratio=decrease";
            }),

        // ── 视频 ──
        VideoTarget("mp4", "MP4", ".mp4", "H.264 + AAC，兼容性最好",
            o => new[]
            {
                "-c:v", "libx264", "-preset", "medium", "-crf", o.Crf.ToString(),
                "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", o.AudioBitrateKbps + "k",
                "-movflags", "+faststart"
            }),
        VideoTarget("mkv", "MKV", ".mkv", "Matroska，字幕/多轨友好",
            o => new[]
            {
                "-c:v", "libx264", "-preset", "medium", "-crf", o.Crf.ToString(),
                "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", o.AudioBitrateKbps + "k"
            }),
        VideoTarget("webm", "WEBM", ".webm", "VP9 + Opus，网页友好",
            o => new[]
            {
                "-c:v", "libvpx-vp9", "-crf", Math.Max(0, o.Crf + 6).ToString(),
                "-b:v", "0", "-deadline", "realtime", "-cpu-used", "5", "-row-mt", "1",
                "-c:a", "libopus", "-b:a", o.AudioBitrateKbps + "k"
            }),
        VideoTarget("mov", "MOV", ".mov", "QuickTime 容器",
            o => new[]
            {
                "-c:v", "libx264", "-preset", "medium", "-crf", o.Crf.ToString(),
                "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", o.AudioBitrateKbps + "k"
            }),
        VideoTarget("avi", "AVI", ".avi", "老式容器，兼容性广",
            o => new[] { "-c:v", "mpeg4", "-q:v", "4", "-c:a", "libmp3lame", "-b:a", o.AudioBitrateKbps + "k" }),
        // GIF 预设与 Filee 内置 GIF 一致：12fps、宽度上限 480、保持宽高比
        VideoTarget("gif", "GIF", ".gif", "动图：12fps / 宽 480（与 Filee 内置 GIF 预设一致）",
            o => new[] { "-loop", "0" },
            o => GifFilter(o),
            // 静态图片只有 1 帧：fps 滤镜会让输出为空，改成单帧直出
            (o, src) => src == MediaKind.Image ? GifStillFilter(o) : GifFilter(o)),

        // ── 音频 ──
        AudioTarget("mp3", "MP3", ".mp3", "通用有损音频",
            o => new[] { "-vn", "-c:a", "libmp3lame", "-b:a", o.AudioBitrateKbps + "k" }),
        AudioTarget("m4a", "M4A", ".m4a", "AAC 音频（iTunes 友好）",
            o => new[] { "-vn", "-c:a", "aac", "-b:a", o.AudioBitrateKbps + "k" }),
        AudioTarget("aac", "AAC", ".aac", "裸 AAC 码流",
            o => new[] { "-vn", "-c:a", "aac", "-b:a", o.AudioBitrateKbps + "k" }),
        AudioTarget("flac", "FLAC", ".flac", "无损音频",
            o => new[] { "-vn", "-c:a", "flac", "-compression_level", "8" }),
        AudioTarget("wav", "WAV", ".wav", "未压缩 PCM",
            o => new[] { "-vn", "-c:a", "pcm_s16le" }),
        AudioTarget("ogg", "OGG", ".ogg", "Vorbis 音频",
            o => new[] { "-vn", "-c:a", "libvorbis", "-q:a", "5" }),
        AudioTarget("opus", "OPUS", ".opus", "Opus 语音/音乐优化",
            o => new[] { "-vn", "-c:a", "libopus", "-b:a", o.AudioBitrateKbps + "k" })
    };

    /// <summary>画质预设档位。</summary>
    public static readonly IReadOnlyList<QualityPreset> Presets = new List<QualityPreset>
    {
        new("高质量（体积大）", new ConvertOptions { Crf = 18, AudioBitrateKbps = 320 }),
        new("标准（推荐）", new ConvertOptions { Crf = 23, AudioBitrateKbps = 192 }),
        new("小体积（分享友好）", new ConvertOptions { Crf = 30, AudioBitrateKbps = 128 })
    };

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tiff", ".tif", ".qoi", ".avif", ".ico", ".heic" };

    private static readonly HashSet<string> AnimatedExts = new(StringComparer.OrdinalIgnoreCase)
    { ".gif", ".apng" };

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    { ".mp4", ".mkv", ".webm", ".mov", ".avi", ".flv", ".wmv", ".ts", ".m2ts", ".3gp", ".m4v", ".mpg", ".mpeg", ".vob", ".ogv" };

    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
    { ".mp3", ".m4a", ".aac", ".flac", ".wav", ".ogg", ".opus", ".wma", ".ape", ".wv", ".aiff", ".m4b" };

    /// <summary>静态图像编码器名（用于扩展名未知时兜底判定大类）。</summary>
    private static readonly HashSet<string> ImageCodecs = new(StringComparer.OrdinalIgnoreCase)
    { "png", "mjpeg", "jpeg2000", "webp", "bmp", "tiff", "tiff_gray", "gif", "qoi", "targa", "pcx", "ppm", "pgm", "exr", "dpx", "jpegls" };

    /// <summary>按扩展名粗判媒体大类（未知返回 null）。</summary>
    public static MediaKind? KindOf(string path)
    {
        var ext = Path.GetExtension(path);
        if (ImageExts.Contains(ext)) return MediaKind.Image;
        if (AnimatedExts.Contains(ext)) return MediaKind.Animated;
        if (VideoExts.Contains(ext)) return MediaKind.Video;
        if (AudioExts.Contains(ext)) return MediaKind.Audio;
        return null;
    }

    /// <summary>
    /// 给定输入类型，返回「说得通」的目标格式：
    /// 静态图片 → 静态图片 + 视频/动图（ffmpeg 原生支持，批量混排时不因一张图卡住整批）；
    /// 动图 → 静态图片 / 视频；视频 → 视频 / 音频；音频 → 音频。
    /// </summary>
    public static IReadOnlyList<ConvertTarget> TargetsFor(MediaKind kind) => kind switch
    {
        MediaKind.Image => Targets.Where(t => t.Kind is MediaKind.Image or MediaKind.Video).ToList(),
        MediaKind.Animated => Targets.Where(t => t.Kind is MediaKind.Image or MediaKind.Video).ToList(),
        MediaKind.Video => Targets.Where(t => t.Kind is MediaKind.Video or MediaKind.Audio).ToList(),
        MediaKind.Audio => Targets.Where(t => t.Kind == MediaKind.Audio).ToList(),
        _ => Array.Empty<ConvertTarget>()
    };

    private static int JpegQ(int crf) => Math.Clamp(31 - (crf - 18) * 3, 2, 31);
    private static int WebpQ(int crf) => Math.Clamp(90 - (crf - 18) * 6, 30, 90);

    /// <summary>GIF 调色板滤镜（12fps + 宽上限 480），与 Filee 内置 GIF 预设一致。</summary>
    private static string GifFilter(ConvertOptions o)
    {
        int w = o.MaxWidth > 0 ? Math.Min(o.MaxWidth, 480) : 480;
        return $"fps=12,scale={w}:-1:flags=lanczos,split[a][b];[a]palettegen[p];[b][p]paletteuse";
    }

    /// <summary>静态图片 → GIF：只有 1 帧，去掉 fps 滤镜（否则 ffmpeg 输出为空文件）。</summary>
    private static string GifStillFilter(ConvertOptions o)
    {
        int w = o.MaxWidth > 0 ? Math.Min(o.MaxWidth, 480) : 480;
        return $"scale={w}:-1:flags=lanczos,split[a][b];[a]palettegen[p];[b][p]paletteuse";
    }

    /// <summary>探测媒体信息（时长/分辨率/音轨），失败返回 null。</summary>
    public static MediaInfo? Probe(string path)
    {
        try
        {
            EnsureFfmpeg();
            var psi = new ProcessStartInfo
            {
                FileName = FfmpegPath,
                Arguments = "-hide_banner -i \"" + path + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8
            };
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(20000);

            var dur = Regex.Match(err, @"Duration:\s*(\d+):(\d+):(\d+\.\d+)");
            double seconds = 0;
            if (dur.Success)
                seconds = int.Parse(dur.Groups[1].Value) * 3600
                          + int.Parse(dur.Groups[2].Value) * 60
                          + double.Parse(dur.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);

            var dim = Regex.Match(err, @",\s*(\d{2,5})x(\d{2,5})[\s,\[]");
            int w = dim.Success ? int.Parse(dim.Groups[1].Value) : 0;
            int h = dim.Success ? int.Parse(dim.Groups[2].Value) : 0;

            bool hasAudio = err.Contains("Audio:", StringComparison.OrdinalIgnoreCase);
            bool hasVideo = err.Contains("Video:", StringComparison.OrdinalIgnoreCase);

            // 大类判定：扩展名优先（ffmpeg 对静态 PNG 同样会报 "Video: png"，不能只看流类型）；
            // 扩展名不认识时再用流信息兜底。
            var kind = KindOf(path);
            if (kind == null)
            {
                var stream = Regex.Match(err, @"Stream #\d+:\d+.*?:\s*(Video|Audio|Subtitle):\s*([A-Za-z0-9_]+)");
                var type = stream.Success ? stream.Groups[1].Value : "";
                var codec = stream.Success ? stream.Groups[2].Value : "";
                kind = type.Equals("Audio", StringComparison.OrdinalIgnoreCase) ? MediaKind.Audio
                    : type.Equals("Video", StringComparison.OrdinalIgnoreCase) && ImageCodecs.Contains(codec) ? MediaKind.Image
                    : hasVideo ? MediaKind.Video
                    : hasAudio ? MediaKind.Audio
                    : MediaKind.Image;
            }

            return new MediaInfo(kind.Value, seconds, w, h, hasAudio);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>ffmpeg 可执行文件路径（由 App 层在释放内嵌组件后注入）。</summary>
    public static string FfmpegPath { get; set; } = "";

    /// <summary>ffmpeg 路径提供器（App 层注入：释放内嵌组件并返回路径）。</summary>
    public static Func<string>? FfmpegPathProvider { get; set; }

    /// <summary>确保 ffmpeg 已就绪（App 层负责释放内嵌组件并设置 FfmpegPath）。</summary>
    public static void EnsureFfmpeg()
    {
        if (string.IsNullOrEmpty(FfmpegPath))
            FfmpegPath = FfmpegPathProvider?.Invoke() ?? "";
        if (string.IsNullOrEmpty(FfmpegPath) || !File.Exists(FfmpegPath))
            throw new InvalidOperationException("ffmpeg 尚未就绪");
    }

    /// <summary>
    /// 执行转换。progress 回调 0-100（基于 ffmpeg -progress 的 out_time 与总时长比值）。
    /// </summary>
    public static async Task<ConvertResult> ConvertAsync(
        string input, ConvertTarget target, string outputDir,
        ConvertOptions options, IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string? output = null;
        try
        {
            EnsureFfmpeg();
            if (!File.Exists(input)) return new ConvertResult(false, null, "源文件不存在：" + input);

            Directory.CreateDirectory(outputDir);
            var stem = Path.GetFileNameWithoutExtension(input);
            output = Path.Combine(outputDir, stem + target.Ext);

            var args = new List<string>
            {
                "-hide_banner", "-nostdin", "-y"
            };

            // 源类型：静态图片作源时，视频目标需要「循环读取 + 限定时长」才能得到正常可播的视频
            var sourceKind = KindOf(input);
            bool stillSource = sourceKind == MediaKind.Image;
            bool stillToVideo = stillSource && target.Kind == MediaKind.Video && target.Key != "gif";
            if (stillToVideo) args.AddRange(new[] { "-loop", "1" });

            args.Add("-i");
            args.Add("\"" + input + "\"");

            // 滤镜链：优先用「按源类型的滤镜」，其次目标自带滤镜，最后按尺寸/帧率生成
            string? filter = target.FilterBySource?.Invoke(options, sourceKind);
            if (filter == null && target.Filter != null) filter = target.Filter(options);
            if (filter == null && target.Kind != MediaKind.Audio)
            {
                var parts = new List<string>();
                if (options.MaxWidth > 0 || options.MaxHeight > 0)
                {
                    var w = options.MaxWidth > 0 ? "min(iw\\," + options.MaxWidth + ")" : "iw";
                    var h = options.MaxHeight > 0 ? "min(ih\\," + options.MaxHeight + ")" : "ih";
                    parts.Add($"scale={w}:{h}:force_original_aspect_ratio=decrease");
                }
                if (options.Fps > 0) parts.Add("fps=" + options.Fps);
                if (parts.Count > 0) filter = string.Join(",", parts);
            }
            if (!string.IsNullOrEmpty(filter))
            {
                args.Add("-vf");
                args.Add("\"" + filter + "\"");
            }

            if (target.Kind == MediaKind.Video && !options.KeepAudio && target.Key != "gif")
                args.Add("-an");

            args.AddRange(target.Args(options));
            if (stillToVideo) args.AddRange(new[] { "-t", "1" });
            args.Add("-progress");
            args.Add("pipe:1");
            args.Add("-nostats");
            args.Add("\"" + output + "\"");

            var psi = new ProcessStartInfo
            {
                FileName = FfmpegPath,
                Arguments = string.Join(" ", args),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var p = Process.Start(psi)!;
            var stderrTail = new StringBuilder();
            var errTask = Task.Run(() =>
            {
                string? line;
                while ((line = p.StandardError.ReadLine()) != null)
                {
                    lock (stderrTail)
                    {
                        stderrTail.AppendLine(line);
                        if (stderrTail.Length > 4000) stderrTail.Remove(0, stderrTail.Length - 4000);
                    }
                }
            });

            // 总时长（用于百分比）
            var info = Probe(input);
            double total = info?.DurationSeconds ?? 0;

            var outTask = Task.Run(() =>
            {
                string? line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    if (!line.StartsWith("out_time_us=", StringComparison.Ordinal)) continue;
                    var v = line["out_time_us=".Length..].Trim();
                    if (!long.TryParse(v, out var us)) continue;
                    if (total <= 0) continue;
                    double pct = us / 1_000_000.0 / total * 100.0;
                    progress?.Report(Math.Clamp(pct, 0, 100));
                }
            });

            await p.WaitForExitAsync(ct);
            await Task.WhenAll(errTask, outTask);

            if (p.ExitCode != 0)
            {
                string tail;
                lock (stderrTail) tail = stderrTail.ToString().Trim();
                var last = tail.Split('\n').Select(l => l.Trim())
                    .LastOrDefault(l => l.Length > 0) ?? "";
                return new ConvertResult(false, output,
                    "转换失败（ffmpeg " + p.ExitCode + "）：" + (last.Length > 200 ? last[..200] : last));
            }

            if (!File.Exists(output) || new FileInfo(output).Length == 0)
                return new ConvertResult(false, output, "转换失败：未生成输出文件");

            // 校验产物确实是可用的媒体（防止 ffmpeg 退出码为 0 却只写出一个残缺壳）
            var verify = Probe(output);
            bool valid = verify != null && (verify.Width > 0 || verify.DurationSeconds > 0);
            if (!valid)
                return new ConvertResult(false, output,
                    "转换失败：输出文件无效（" + new FileInfo(output).Length + " 字节）");

            progress?.Report(100);
            return new ConvertResult(true, output, null);
        }
        catch (OperationCanceledException)
        {
            TryDelete(output);
            return new ConvertResult(false, null, "已取消");
        }
        catch (Exception ex)
        {
            return new ConvertResult(false, null, ex.Message);
        }
    }

    private static void TryDelete(string? path)
    {
        try { if (path != null && File.Exists(path)) File.Delete(path); } catch { }
    }
}
