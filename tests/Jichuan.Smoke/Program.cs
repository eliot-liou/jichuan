using System.Diagnostics;
using System.Text;
using Jichuan.Core.Media;

// 真实 ffmpeg 端到端冒烟：生成样本 → 逐目标格式转换 → 校验产物
var ffmpeg = Environment.GetEnvironmentVariable("JC_FFMPEG")
             ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Jichuan", "tools", "ffmpeg.exe");
if (!File.Exists(ffmpeg)) { Console.WriteLine("FAIL 找不到 ffmpeg: " + ffmpeg); return 1; }
FormatConverter.FfmpegPath = ffmpeg;
Console.WriteLine("ffmpeg: " + ffmpeg);

var root = Path.Combine(Path.GetTempPath(), "jc_smoke_" + DateTime.Now.ToString("yyyyMMddHHmmss"));
Directory.CreateDirectory(root);
var inDir = Path.Combine(root, "in");
var outDir = Path.Combine(root, "out");
Directory.CreateDirectory(inDir);
Directory.CreateDirectory(outDir);

int pass = 0, fail = 0;
void Check(bool ok, string msg)
{
    Console.WriteLine((ok ? "PASS  " : "FAIL  ") + msg);
    if (ok) pass++; else fail++;
}

int Run(string args)
{
    var psi = new ProcessStartInfo { FileName = ffmpeg, Arguments = args, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
    using var p = Process.Start(psi)!;
    var err = p.StandardError.ReadToEnd();
    p.WaitForExit();
    return p.ExitCode;
}

// ── 1. 生成样本 ─────────────────────────────────────────────
var mp4 = Path.Combine(inDir, "sample.mp4");
Check(Run($"-hide_banner -nostdin -y -f lavfi -i testsrc=size=640x360:rate=25:duration=3 -f lavfi -i sine=frequency=440:duration=3 -c:v libx264 -pix_fmt yuv420p -c:a aac -shortest \"{mp4}\"") == 0,
    "生成测试用 MP4（640x360 / 3s / 带音轨）");

var png = Path.Combine(inDir, "sample.png");
Check(Run($"-hide_banner -nostdin -y -f lavfi -i testsrc=size=800x600:duration=0.1 -frames:v 1 \"{png}\"") == 0, "生成测试用 PNG（800x600）");

var mp3 = Path.Combine(inDir, "sample.mp3");
Check(Run($"-hide_banner -nostdin -y -f lavfi -i sine=frequency=330:duration=2 -c:a libmp3lame -b:a 128k \"{mp3}\"") == 0, "生成测试用 MP3");

var gifSrc = Path.Combine(inDir, "sample.gif");
Check(Run($"-hide_banner -nostdin -y -f lavfi -i testsrc=size=320x240:rate=10:duration=2 -vf \"fps=10,scale=320:-1,split[a][b];[a]palettegen[p];[b][p]paletteuse\" -loop 0 \"{gifSrc}\"") == 0, "生成测试用动图 GIF");

// ── 2. 探测 ─────────────────────────────────────────────────
var info = FormatConverter.Probe(mp4);
Check(info != null && info.Kind == MediaKind.Video && info.HasAudio && info.Width == 640 && info.Height == 360,
    $"探测 MP4：kind={info?.Kind} {info?.Width}x{info?.Height} 时长={info?.DurationSeconds:F2}s 音轨={info?.HasAudio}");
var pinfo = FormatConverter.Probe(png);
Check(pinfo != null && pinfo.Kind == MediaKind.Image && pinfo.Width == 800 && pinfo.Height == 600,
    $"探测 PNG：kind={pinfo?.Kind} {pinfo?.Width}x{pinfo?.Height}");

// ── 3. 目标矩阵转换 ─────────────────────────────────────────
async Task Do(string src, string key, string label)
{
    var target = FormatConverter.Targets.FirstOrDefault(t => t.Key == key);
    if (target == null) { Check(false, $"{label}：目标键不存在 {key}"); return; }
    var prog = new List<double>();
    var res = await FormatConverter.ConvertAsync(src, target, outDir, new ConvertOptions(), new Progress<double>(d => prog.Add(d)));
    var size = res.OutputPath != null && File.Exists(res.OutputPath) ? new FileInfo(res.OutputPath).Length : 0;
    // 产物必须是可用的媒体：有分辨率（图像/视频）或时长（音视频）
    var vi = res.OutputPath != null && File.Exists(res.OutputPath) ? FormatConverter.Probe(res.OutputPath) : null;
    bool usable = vi != null && (vi.Width > 0 || vi.DurationSeconds > 0);
    Check(res.Success && size > 0 && usable,
        $"{label}：{Path.GetFileName(res.OutputPath ?? "?")} 生成 {size} 字节"
        + (vi == null ? "" : $"（{vi.Width}x{vi.Height} {vi.DurationSeconds:F2}s）")
        + (res.Success ? "" : " → 错误：" + res.Error));
}

await Do(mp4, "mp3", "MP4 → MP3");
await Do(mp4, "m4a", "MP4 → M4A");
await Do(mp4, "flac", "MP4 → FLAC");
await Do(mp4, "wav", "MP4 → WAV");
await Do(mp4, "ogg", "MP4 → OGG");
await Do(mp4, "opus", "MP4 → OPUS");
await Do(mp4, "aac", "MP4 → AAC");
await Do(mp4, "mp4", "MP4 → MP4（重编码）");
await Do(mp4, "mkv", "MP4 → MKV");
await Do(mp4, "webm", "MP4 → WEBM");
await Do(mp4, "mov", "MP4 → MOV");
await Do(mp4, "avi", "MP4 → AVI");
await Do(mp4, "gif", "MP4 → GIF");
await Do(png, "png", "PNG → PNG");
await Do(png, "jpg", "PNG → JPG");
await Do(png, "webp", "PNG → WEBP");
await Do(png, "bmp", "PNG → BMP");
await Do(png, "tiff", "PNG → TIFF");
await Do(png, "qoi", "PNG → QOI");
await Do(png, "avif", "PNG → AVIF");
await Do(png, "ico", "PNG → ICO");
await Do(mp3, "mp3", "MP3 → MP3");
await Do(mp3, "flac", "MP3 → FLAC");
await Do(mp3, "wav", "MP3 → WAV");

// ── 3b. 动图（GIF）目标集合 ─────────────────────────────────
Check(FormatConverter.KindOf(gifSrc) == MediaKind.Animated, "GIF 扩展名判定为动图");
var gifInfo = FormatConverter.Probe(gifSrc);
Check(gifInfo != null && gifInfo.Kind == MediaKind.Animated, $"探测 GIF：kind={gifInfo?.Kind}（预期 Animated）");
var animTargets = FormatConverter.TargetsFor(MediaKind.Animated);
Check(animTargets.Any(t => t.Key == "png") && animTargets.Any(t => t.Key == "mp4") && !animTargets.Any(t => t.Key == "mp3"),
    "动图目标集合 = 静态图 + 视频（不含音频）");
await Do(gifSrc, "mp4", "GIF → MP4");
await Do(gifSrc, "png", "GIF → PNG");

// ── 3c. 静态图片 → 视频/动图（放宽后的目标集） ───────────────
await Do(png, "mp4", "PNG → MP4");
await Do(png, "gif", "PNG → GIF");
await Do(png, "webm", "PNG → WEBM");
await Do(png, "mov", "PNG → MOV");

// ── 4. GIF 预设校验（12fps / 480 宽） ───────────────────────
var gifTarget = FormatConverter.Targets.First(t => t.Key == "gif");
var gifFilter = gifTarget.Filter!(new ConvertOptions());
Check(gifFilter.Contains("fps=12") && gifFilter.Contains("scale=480"),
    "GIF 预设滤镜 = " + gifFilter);
var gifPath = Path.Combine(outDir, "sample.gif");
if (File.Exists(gifPath))
{
    var gi = FormatConverter.Probe(gifPath);
    Check(gi != null && gi.Width == 480, $"GIF 实际宽度 = {gi?.Width}（预期 480）");
}

// ── 5. 尺寸限制滤镜 ─────────────────────────────────────────
var mp4Target = FormatConverter.Targets.First(t => t.Key == "mp4");
var scaled = await FormatConverter.ConvertAsync(mp4, mp4Target, Path.Combine(root, "out2"),
    new ConvertOptions { MaxWidth = 320, MaxHeight = 320, Fps = 15 }, null);
var si = scaled.OutputPath != null ? FormatConverter.Probe(scaled.OutputPath) : null;
Check(scaled.Success && si != null && si.Width == 320 && si.Height == 180,
    $"尺寸/帧率约束：{si?.Width}x{si?.Height}（预期 320x180）");

// ── 6. 错误路径 ─────────────────────────────────────────────
var bad = await FormatConverter.ConvertAsync(Path.Combine(inDir, "notexist.mp4"), mp4Target, outDir, new ConvertOptions(), null);
Check(!bad.Success && (bad.Error ?? "").Contains("源文件不存在"), "错误路径：源文件不存在 → " + bad.Error);

var txt = Path.Combine(inDir, "a.txt");
File.WriteAllText(txt, "x");
Check(FormatConverter.KindOf(txt) == null, "未知扩展名 → null");

Console.WriteLine();
Console.WriteLine($"结果：{pass} 通过，{fail} 失败");
try { Directory.Delete(root, true); } catch { }
return fail == 0 ? 0 : 1;
