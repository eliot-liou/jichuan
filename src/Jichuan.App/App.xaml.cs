using System.Windows;
using Jichuan.App.Services;
using Jichuan.App.Theme;

namespace Jichuan.App;

public partial class App : Application
{
    public static AppSettings Settings { get; private set; } = new();
    public static DownloadService Downloads { get; private set; } = null!;
    private static System.Threading.Mutex? _singleInstanceMutex;

    /// <summary>--log 调试模式：才允许写 startup.log。</summary>
    public static bool VerboseLog { get; private set; }

    /// <summary>--render 截图模式：不读写真实任务文件，演示数据绝不落盘。</summary>
    public static bool RenderMode { get; private set; }

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception, "AppDomain");
        DispatcherUnhandledException += (_, e) => LogCrash(e.Exception, "Dispatcher");
        TaskScheduler.UnobservedTaskException += (_, e) => LogCrash(e.Exception, "Task");
    }

    private static void LogCrash(Exception? ex, string source)
    {
        var text = $"[{source}] {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n{ex}\n\n";
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "crash.log"), text);
        }
        catch
        {
        }
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "jichuan-crash.log"), text);
        }
        catch
        {
        }
        try
        {
            MessageBox.Show(
                $"妙妙小工具启动时遇到错误：\n\n{ex?.Message}\n\n详细信息已写入：\n{Path.Combine(AppContext.BaseDirectory, "crash.log")}",
                "妙妙小工具 - 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            RunStartup(e);
        }
        catch (Exception ex)
        {
            LogCrash(ex, "Startup");
            Shutdown(3);
        }
    }

    private void RunStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 单实例锁：已有实例在运行时直接退出（单实例防重开）
        _singleInstanceMutex = new System.Threading.Mutex(true, @"Local\Jichuan-SingleInstance", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("妙妙小工具已经在运行了（请查看任务栏或系统托盘）。", "妙妙小工具",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var args0 = Environment.GetCommandLineArgs();
        VerboseLog = args0.Contains("--log");
        RenderMode = args0.Contains("--render");

        if (args0.Contains("--selfcheck"))
        {
            int code;
            try
            {
                code = SelfCheck.Run();
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "selfcheck.log"), "FATAL " + ex + "\n");
                }
                catch
                {
                }
                code = 2;
            }
            Shutdown(code);
            return;
        }

        if (args0.Contains("--acceptance"))
        {
            int acc = 0;
            try
            {
                acc = Acceptance.Run();
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "acceptance.log"), "FATAL " + ex + "\n");
                }
                catch
                {
                }
                acc = 2;
            }
            Shutdown(acc);
            return;
        }

        if (args0.Contains("--render"))
        {
            int ri = Array.IndexOf(args0, "--render");
            string dir = ri >= 0 && ri + 1 < args0.Length && !args0[ri + 1].StartsWith("--")
                ? args0[ri + 1]
                : Path.Combine(AppContext.BaseDirectory, "render");
            int code = 0;
            try
            {
                Settings = SettingsService.Load();
                ThemeManager.Apply(Settings.Theme);
                Downloads = new DownloadService(Settings);
                ScreenshotRenderer.Run(dir);
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "render-error.log"), ex + "\n");
                }
                catch
                {
                }
                code = 1;
            }
            Shutdown(code);
            return;
        }

        Settings = SettingsService.Load();

        // 允许命令行临时指定主题（截图验证/快捷切换用）：--theme NightEdition
        int ti = Array.IndexOf(args0, "--theme");
        if (ti >= 0 && ti + 1 < args0.Length && Enum.TryParse<ThemeId>(args0[ti + 1], true, out var tid))
            Settings.Theme = tid;

        ThemeManager.Apply(Settings.Theme);

        var logPath = Path.Combine(AppContext.BaseDirectory, "startup.log");
        // 仅 --log 调试模式才写启动日志；正常运行不在安装目录产生任何日志文件
        bool verbose = args0.Contains("--log");
        void SLog(string s)
        {
            if (!verbose) return;
            try { File.AppendAllText(logPath, s + "\n"); } catch { }
        }
        try { if (File.Exists(logPath)) File.Delete(logPath); } catch { }
        SLog("startup begin, theme=" + Settings.Theme);

        try
        {
            Downloads = new DownloadService(Settings);
            if (!RenderMode) Downloads.Restore();
            SLog("download service ok");
        }
        catch (Exception ex)
        {
            SLog("download service FAIL " + ex);
        }

        try
        {
            var win = new MainWindow();
            MainWindow = win;

            // 截图/调试用：--show <new-task|transfer|settings|home>
            int si = Array.IndexOf(args0, "--show");
            if (si >= 0 && si + 1 < args0.Length)
            {
                switch (args0[si + 1].ToLowerInvariant())
                {
                    case "new-task":
                        win.Show();
                        new Views.NewTaskWindow { Owner = win }.Show();
                        break;
                    case "transfer":
                        win.Show();
                        new Views.TransferWindow { Owner = win }.Show();
                        break;
                    case "settings":
                        win.Show();
                        win.ShowSettings();
                        break;
                    default:
                        win.Show();
                        break;
                }
            }
            else
            {
                win.Show();
            }
            if (Settings.MinimizeToTray) win.EnsureTray();
            SLog("window shown");
        }
        catch (Exception ex)
        {
            SLog("window FAIL " + ex);
            throw;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!RenderMode) { try { Downloads?.SaveTasks(); } catch { } }
        SettingsService.Save(Settings);
        try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}
