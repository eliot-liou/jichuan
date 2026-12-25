using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Jichuan.App.Services;
using Jichuan.App.Theme;
using Jichuan.App.Views;
using Jichuan.Core.Http;

namespace Jichuan.App;

/// <summary>
/// 界面渲染验证：把每个界面离线渲染成 PNG（不弹窗、不打扰用户），
/// 用于检查布局与主题效果。用法：Jichuan.exe --render 输出目录
/// </summary>
public static class ScreenshotRenderer
{
    public static void Run(string dir)
    {
        Directory.CreateDirectory(dir);

        // 示例任务数据（仅渲染用）
        SeedDemoTasks();

        try
        {
            RenderView(new HomeView { DataContext = Jichuan.App.App.Downloads }, 1280, 800, Path.Combine(dir, "home-a.png"));
        }
        catch (Exception ex) { Console.Error.WriteLine("home-a failed: " + ex.Message); }
        // 窄窗口：验证表格走横向滚动、列不再挤压
        try
        {
            RenderView(new HomeView { DataContext = Jichuan.App.App.Downloads }, 1000, 680, Path.Combine(dir, "home-narrow.png"));
        }
        catch (Exception ex) { Console.Error.WriteLine("home-narrow failed: " + ex.Message); }
        try
        {
            RenderView(new SettingsView(), 1280, 800, Path.Combine(dir, "settings.png"));
        }
        catch (Exception ex) { Console.Error.WriteLine("settings failed: " + ex.Message); }
        TryRender(() => RenderWindow(new NewTaskWindow(), Path.Combine(dir, "new-task.png")), "new-task");
        TryRender(() => RenderWindow(new TransferWindow(), Path.Combine(dir, "transfer.png")), "transfer");
        TryRender(() => RenderConvertWindow(dir), "convert");
        if (Jichuan.App.App.Downloads.Tasks.Count > 0)
            TryRender(() => RenderWindow(new DetailWindow(Jichuan.App.App.Downloads.Tasks[0]), Path.Combine(dir, "detail.png")), "detail");

        // 整窗（标题栏 + 侧栏 + 首页 + 状态栏）——用于核对与 Electron 版框架的一致性
        TryRender(() =>
        {
            var mw = new MainWindow { AllowClose = true };
            mw.PrepareForRender();
            RenderWindow(mw, Path.Combine(dir, "frame.png"));
        }, "frame");
        try
        {
            ThemeManager.Apply(ThemeId.NightEdition);
            RenderView(new HomeView { DataContext = Jichuan.App.App.Downloads }, 1280, 800, Path.Combine(dir, "home-night.png"));
            ThemeManager.Apply(ThemeId.Doodle);
            RenderView(new HomeView { DataContext = Jichuan.App.App.Downloads }, 1280, 800, Path.Combine(dir, "home-doodle.png"));
            ThemeManager.Apply(Jichuan.App.App.Settings.Theme);
        }
        catch (Exception ex) { Console.Error.WriteLine("variants failed: " + ex.Message); }
    }

    private static void TryRender(Action action, string name)
    {
        try { action(); }
        catch (Exception ex) { Console.Error.WriteLine(name + " failed: " + ex.Message); }
    }

    /// <summary>渲染格式转换窗口：造两个演示媒体文件（图片 + 视频）填入列表再整窗出图。</summary>
    private static void RenderConvertWindow(string dir)
    {
        var demoDir = Path.Combine(dir, "_demo");
        Directory.CreateDirectory(demoDir);

        var png = Path.Combine(demoDir, "风景壁纸.png");
        var mp4 = Path.Combine(demoDir, "航拍片段.mp4");

        string ff = Jichuan.Core.Media.FormatConverter.FfmpegPath;
        if (!File.Exists(ff))
        {
            try { ff = Services.YtDlpService.FfmpegPath; Services.YtDlpService.EnsureTool(); }
            catch { }
        }
        if (File.Exists(ff))
        {
            RunTool(ff, "-hide_banner -nostdin -y -f lavfi -i testsrc=size=640x400:duration=0.1 -frames:v 1 \"" + png + "\"");
            RunTool(ff, "-hide_banner -nostdin -y -f lavfi -i testsrc=size=640x360:rate=25:duration=2 " +
                       "-f lavfi -i sine=frequency=440:duration=2 -c:v libx264 -pix_fmt yuv420p -c:a aac -shortest \"" + mp4 + "\"");
        }

        var files = new List<string>();
        if (File.Exists(png)) files.Add(png);
        if (File.Exists(mp4)) files.Add(mp4);

        var win = new ConvertWindow();
        if (files.Count > 0) win.AddFiles(files);
        RenderWindow(win, Path.Combine(dir, "convert.png"));
    }

    private static void RunTool(string file, string args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = file,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(30000);
        }
        catch { }
    }

    private static void SeedDemoTasks()
    {
        var tasks = Jichuan.App.App.Downloads.Tasks;
        if (tasks.Count > 0) return;

        var a = new TaskViewModel
        {
            Kind = TaskKind.Http,
            Url = "https://releases.ubuntu.com/24.04/ubuntu-24.04.2-desktop-amd64.iso",
            SaveDir = Jichuan.App.App.Settings.DownloadDir,
            Name = "ubuntu-24.04.2-desktop-amd64.iso"
        };
        // 造一段速度历史 + 16 段分段进度（供详情页展示）
        var demoJob = new DownloadJob
        {
            Url = a.Url,
            SavePath = Path.Combine(a.SaveDir, a.Name),
            TotalBytes = 5_680_000_000,
            Threads = 16
        };
        long segLen = 5_680_000_000 / 16;
        for (int s = 0; s < 16; s++)
        {
            var seg = new SegmentState { Start = s * segLen, End = s == 15 ? 5_680_000_000 : (s + 1) * segLen };
            seg.Done = s < 13 ? seg.Length : s == 13 ? (long)(seg.Length * 0.5) : 0;
            demoJob.Segments.Add(seg);
        }
        a.Job = demoJob;

        for (int i = 0; i < 42; i++)
        {
            double frac = 0.82 * (i + 1) / 42.0;
            double speed = 38_000_000 + 6_000_000 * Math.Sin(i / 3.2);
            a.ApplyProgress(new DownloadProgress
            {
                Downloaded = (long)(5_680_000_000 * frac),
                Total = 5_680_000_000,
                SpeedBps = speed,
                Status = DownloadStatus.Running
            });
        }
        tasks.Add(a);

        var b = new TaskViewModel
        {
            Kind = TaskKind.Http,
            Url = "https://pan.baidu.com/...",
            SaveDir = Jichuan.App.App.Settings.DownloadDir,
            Name = "川西自驾航拍素材合集 2025.zip"
        };
        b.ApplyProgress(new DownloadProgress
        {
            Downloaded = 44_900_000_000,
            Total = 128_400_000_000,
            SpeedBps = 21_800_000,
            Status = DownloadStatus.Running
        });
        tasks.Add(b);
    }

    private static void RenderView(FrameworkElement view, int width, int height, string file)
    {
        // 用主题背景色打底：离线渲染没有窗口背景，深色前景文字才可见（否则误判布局崩坏）
        var host = new Border { Background = (Brush)Application.Current.Resources["Brush.Bg"], Child = view, Width = width, Height = height };
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();

        if (view is HomeView home)
        {
            home.RefreshForRender();
            host.Measure(new Size(width, height));
            host.Arrange(new Rect(0, 0, width, height));
            host.UpdateLayout();
        }

        var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(host);
        Save(bmp, file);
    }

    private static void RenderWindow(Window window, string file)
    {
        var content = (FrameworkElement)window.Content;
        double width = window.Width > 0 ? window.Width : 800;

        // 离线渲染没有窗口背景：用主题背景色打底，避免透明区域误判为黑块
        // （先把内容从 Window 逻辑树摘下，否则挂到 Border 会抛"已是逻辑子元素"）
        window.Content = null;
        var host = new Border { Background = (Brush)Application.Current.Resources["Brush.Bg"], Child = content };

        content.Measure(new Size(width, double.PositiveInfinity));
        var desired = content.DesiredSize;
        double height = window.SizeToContent == SizeToContent.Height
            ? Math.Max(desired.Height, 80)
            : (window.Height > 0 ? window.Height : desired.Height);

        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();

        int w = (int)Math.Ceiling(width);
        int h = (int)Math.Ceiling(height);
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(host);
        Save(bmp, file);

        try { window.Close(); } catch { }
    }

    private static void Save(BitmapSource bmp, string file)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(file);
        encoder.Save(fs);
    }
}
