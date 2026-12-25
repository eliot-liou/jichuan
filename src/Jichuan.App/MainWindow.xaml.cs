using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.ComponentModel;
using System.Windows.Media;
using Jichuan.App.Services;
using Jichuan.App.Theme;
using Jichuan.App.Views;

namespace Jichuan.App;

public partial class MainWindow : Window
{
    private static void SLog(string s)
    {
        // 仅 --log 调试模式写启动日志（正常运行不产生 startup.log）
        if (!App.VerboseLog) return;
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "startup.log"), "MW " + s + "\n"); } catch { }
    }

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly HomeView _home = new();
    private bool _homeLoaded;
    private TrayService? _tray;

    public static MainWindow Instance { get; private set; } = null!;

    /// <summary>为 true 时允许真正关闭窗口（退出程序）。</summary>
    public bool AllowClose { get; set; }

    public void EnsureTray() => _tray ??= new TrayService(this);

    /// <summary>从托盘恢复主窗口。</summary>
    public void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    /// <summary>退出程序（绕过“最小化到托盘”的关闭拦截）。</summary>
    public void ExitApplication()
    {
        AllowClose = true;
        Application.Current.Shutdown();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose && App.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            EnsureTray();
            _tray?.ShowBalloon("妙妙小工具仍在后台运行", "下载任务会继续，双击托盘图标可恢复窗口。");
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _tray?.Dispose();
        _tray = null;
        base.OnClosed(e);
    }

    public MainWindow()
    {
        SLog("ctor begin");
        InitializeComponent();

        // 按屏幕工作区自适应，避免高 DPI 小屏下窗口超出屏幕
        var wa = SystemParameters.WorkArea;
        MaxWidth = wa.Width;
        MaxHeight = wa.Height;
        MinWidth = Math.Min(1000, wa.Width);
        MinHeight = Math.Min(640, wa.Height);
        // 打开默认 1280×800（不铺满全屏）；侧栏默认折叠，需右上 ☰ 展开
        Width = Math.Min(1280, wa.Width);
        Height = Math.Min(800, wa.Height);
        SLog($"sized {Width:F0}x{Height:F0} workarea={wa.Width:F0}x{wa.Height:F0}");

        SLog("InitializeComponent done");
        Instance = this;
        _timer.Tick += (_, _) => UpdateStatus();
        _timer.Start();
        Loaded += (_, _) => { SLog("Loaded"); EnsureTray(); ShowHome(); };
        // 任务结束 → 托盘气泡通知（成功/失败；回调可能来自引擎线程，需调度回 UI）
        App.Downloads.TaskEnded += (vm, ok) => Dispatcher.BeginInvoke(() =>
        {
            EnsureTray();
            // 任务名兜底：元数据阶段失败的视频任务可能还没有名字
            var name = string.IsNullOrWhiteSpace(vm.Name) ? vm.KindText : vm.Name;
            if (ok)
            {
                _tray?.ShowBalloon("下载完成", name);
            }
            else
            {
                var reason = string.IsNullOrWhiteSpace(vm.Error)
                    ? "原因未提供：请打开任务详情查看；若为境外站点请检查代理是否生效"
                    : vm.Error;
                _tray?.ShowBalloon("下载失败：" + name, reason, error: true);
            }
        });
        ThemeManager.Changed += UpdateStatus;
        UpdateStatus();
        SLog("ctor end");
    }

    private void ShowHome()
    {
        if (!_homeLoaded)
        {
            _home.DataContext = App.Downloads;
            _homeLoaded = true;
        }
        // 必须每次重新挂载：从设置页返回时 ContentHost 里还是旧页面
        if (!ReferenceEquals(ContentHost.Content, _home))
            ContentHost.Content = _home;
    }

    /// <summary>截图/调试用：直接切到设置页。</summary>
    public void ShowSettings()
    {
        NavSettings.IsChecked = true;
        ContentHost.Content = new SettingsView();
    }

    /// <summary>离线渲染用：不触发 Loaded 也把首页挂进主区并刷新统计；展开侧栏以便核验结构。</summary>
    public void PrepareForRender()
    {
        SidebarHost.Visibility = Visibility.Visible;
        ShowHome();
        _home.RefreshForRender();
    }

    private void SidebarToggle_Click(object sender, RoutedEventArgs e)
    {
        SidebarHost.Visibility = SidebarHost.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void GroupHead_Click(object sender, RoutedEventArgs e)
    {
        // 整行点击 = 展开/收起（与 Electron 折叠树一致），箭头 -90° ↔ 0°
        bool open = GroupHead.IsChecked == true;
        NavChildren.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (Chevron.RenderTransform is RotateTransform rt) rt.Angle = open ? 0 : -90;

        // 点击「全部任务」= 查看全部任务（与 Electron #/home?f=all 一致）
        ClearNavSelection();
        ShowHome();
        _home.SetFilter(null);
    }

    /// <summary>取消其它导航项选中（组头不是 RadioButton，不参与 GroupName）。</summary>
    private void ClearNavSelection()
    {
        NavRunning.IsChecked = false;
        NavDone.IsChecked = false;
        NavFailed.IsChecked = false;
        NavHttp.IsChecked = false;
        NavBt.IsChecked = false;
        NavTransfer.IsChecked = false;
        NavConvert.IsChecked = false;
        NavSettings.IsChecked = false;
    }

    /// <summary>打开格式转换窗口（可预置文件）。</summary>
    public void OpenConvert(IEnumerable<string>? files = null)
    {
        var win = new Views.ConvertWindow { Owner = this };
        if (files != null) win.AddFiles(files);
        win.Show();
    }

    private void Nav_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        if (NavSettings.IsChecked == true)
        {
            ContentHost.Content = new SettingsView();
            return;
        }

        if (NavConvert.IsChecked == true)
        {
            // 格式转换是独立窗口（拖拽 + 参数面板），切回首页并打开
            NavConvert.IsChecked = false;
            ShowHome();
            OpenConvert();
            return;
        }

        ShowHome();
        if (NavRunning.IsChecked == true)
            _home.SetFilter(t => t.StatusText is "下载中" or "获取元数据中" or "等待中" or "探测中" or "排队" ||
                                  t.StatusText.StartsWith("转换 GIF 中"));
        else if (NavDone.IsChecked == true)
            _home.SetFilter(t => t.StatusText == "已完成");
        else if (NavFailed.IsChecked == true)
            _home.SetFilter(t => t.StatusText == "出错");
        else if (NavHttp.IsChecked == true)
            _home.SetFilter(t => t.Kind == TaskKind.Http);
        else if (NavBt.IsChecked == true)
            _home.SetFilter(t => t.Kind == TaskKind.Bt);
        else if (NavTransfer.IsChecked == true)
            _home.SetFilter(t => t.Kind == TaskKind.Transfer);
        else
            _home.SetFilter(null);
    }

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key]!;

    private void UpdateStatus()
    {
        try
        {
            var tasks = App.Downloads.Tasks;
            int running = tasks.Count(t => t.StatusText is "下载中" or "获取元数据中");
            double speed = tasks.Sum(t => t.SpeedBps);
            string engineTxt = running > 0
                ? $"引擎运行中 · {(App.Settings?.DefaultThreads ?? 16)} 线程 / 任务"
                : "引擎就绪";

            // 侧栏计数（与 Electron taskCounts 一致）
            NavAllCount.Text = tasks.Count.ToString();
            NavRunningCount.Text = running.ToString();
            NavDoneCount.Text = tasks.Count(t => t.StatusText == "已完成").ToString();
            NavFailedCount.Text = tasks.Count(t => t.StatusText == "出错").ToString();
            NavHttpCount.Text = tasks.Count(t => t.Kind == TaskKind.Http).ToString();
            NavBtCount.Text = tasks.Count(t => t.Kind == TaskKind.Bt).ToString();
            NavTransferCount.Text = tasks.Count(t => t.Kind == TaskKind.Transfer).ToString();

            // 标题栏连接状态 + 状态栏（Electron：运行中蓝点，空闲绿点）
            var dotRunning = Res("Brush.Primary");
            var dotOk = Res("Brush.Ok");
            ConnDot.Fill = running > 0 ? dotRunning : dotOk;
            SbDot.Fill = running > 0 ? dotRunning : dotOk;
            EngineStatus.Text = engineTxt;
            StatusLeft.Text = engineTxt;
            StatusSpeed.Text = $"全局下载 {TaskViewModel.FormatSize((long)speed)}/s";

            // 右侧磁盘（Electron：前两个盘符 "C: 剩余 X"）
            try
            {
                var drv = System.IO.DriveInfo.GetDrives()
                    .Where(d => d.IsReady && d.DriveType == System.IO.DriveType.Fixed)
                    .OrderBy(d => d.Name).Take(2)
                    .Select(d => $"{d.Name[0]}: 剩余 {TaskViewModel.FormatSize(d.AvailableFreeSpace)}");
                StatusDrives.Text = string.Join("　", drv);
            }
            catch
            {
                StatusDrives.Text = "—";
            }
        }
        catch
        {
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Max_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
