using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Jichuan.App.Services;

namespace Jichuan.App.Views;

public partial class HomeView : UserControl
{
    private Func<TaskViewModel, bool>? _filter;
    private string _search = "";
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    // 速度走势采样（与 Electron sparkPath 一致：最近 N 个采样点）
    private readonly List<double> _hist = new(40);

    // 今日已传输累计（对应 Electron localStorage jc_day_*）
    private static long _todayBytes;
    private static string _todayKey = "";

    public HomeView()
    {
        InitializeComponent();
        // 表格宽度跟随视口：视口 ≥ 920 撑满（不出现横向滚动条），< 920 固定 920 出滚动条
        TableScroll.SizeChanged += (_, e) => TableGrid.MaxWidth = Math.Max(920, e.NewSize.Width);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        App.Downloads.Tasks.CollectionChanged += Tasks_Changed;
        foreach (var t in App.Downloads.Tasks) t.PropertyChanged += Task_PropertyChanged;
        _timer.Tick += (_, _) => UpdateStats();
        _timer.Start();
        ApplyFilter();
        UpdateStats();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        App.Downloads.Tasks.CollectionChanged -= Tasks_Changed;
        foreach (var t in App.Downloads.Tasks) t.PropertyChanged -= Task_PropertyChanged;
        _timer.Stop();
    }

    private void Tasks_Changed(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // 增删任务时同步挂接/解除状态变化监听（Reset 少见，直接全量重挂）
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
        {
            foreach (TaskViewModel vm in e.NewItems!) vm.PropertyChanged += Task_PropertyChanged;
        }
        else if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Remove)
        {
            foreach (TaskViewModel vm in e.OldItems!) vm.PropertyChanged -= Task_PropertyChanged;
        }
        else if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            foreach (var t in App.Downloads.Tasks) t.PropertyChanged += Task_PropertyChanged;
        }
        // 无论当前视图是否带筛选，任务增删都要重建列表（修复：全部任务视图下新建任务不显示）
        ApplyFilter();
    }

    private void Task_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TaskViewModel.StatusText)) return;
        // 状态变化（下载中↔已完成等）时刷新过滤视图；引擎线程回调时调度到 UI 线程
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(ApplyFilter); return; }
        ApplyFilter();
    }

    public void SetFilter(Func<TaskViewModel, bool>? filter)
    {
        _filter = filter;
        ApplyFilter();
    }

    /// <summary>离线渲染用：刷新列表与统计。</summary>
    public void RefreshForRender()
    {
        ApplyFilter();
        UpdateStats();
    }

    private void ApplyFilter()
    {
        IEnumerable<TaskViewModel> tasks = App.Downloads.Tasks;
        if (_filter != null) tasks = tasks.Where(_filter);
        if (!string.IsNullOrWhiteSpace(_search))
            tasks = tasks.Where(t => (t.Name ?? "").Contains(_search, StringComparison.OrdinalIgnoreCase));
        var list = tasks.ToList();
        TaskList.ItemsSource = list;
        EmptyHint.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStats();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        _search = SearchBox.Text.Trim();
        ApplyFilter();
    }

    private void UpdateStats()
    {
        var tasks = App.Downloads.Tasks;
        double speed = tasks.Sum(t => t.SpeedBps);
        int running = tasks.Count(t => t.StatusText is "下载中" or "获取元数据中" ||
                                        t.StatusText.StartsWith("转换 GIF 中") || t.StatusText == "探测中");

        // 全局下载速度 + 走势
        StatSpeed.Text = TaskViewModel.FormatSize((long)speed);
        _hist.Add(speed);
        if (_hist.Count > 40) _hist.RemoveAt(0);
        DrawSpark();

        // 磁盘写入（本地传输引擎速度，无传输任务时为 0）
        double diskSpeed = 0;
        StatDisk.Text = TaskViewModel.FormatSize((long)diskSpeed);
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.IsReady && d.DriveType == DriveType.Fixed && d.Name.StartsWith("C"))
                    {
                        StatDiskSub.Text = $"目标 C: · 剩余 {TaskViewModel.FormatSize(d.AvailableFreeSpace)}";
                        break;
                    }
                }
                catch { /* 单个盘符异常不影响其余 */ }
            }
        }
        catch { StatDiskSub.Text = "—"; }

        // 进行中任务 / 全部任务
        StatRunning.Text = running.ToString();
        StatRunningSub.Text = $"共 {tasks.Count} 个任务";

        // 今日已传输（会话内按天累计）
        var key = DateTime.Now.ToString("yyyy-MM-dd");
        if (key != _todayKey) { _todayKey = key; _todayBytes = 0; }
        _todayBytes += (long)(speed * 0.5);
        StatToday.Text = TaskViewModel.FormatSize(_todayBytes);
        StatTodaySub.Text = DateTime.Now.ToString("yyyy/M/d");
    }

    private void DrawSpark()
    {
        Spark.Children.Clear();
        if (_hist.Count < 2) return;
        double max = Math.Max(_hist.Max(), 1);
        var pts = new List<Point>(_hist.Count);
        for (int i = 0; i < _hist.Count; i++)
            pts.Add(new Point(i * 72.0 / (_hist.Count - 1), 22 - _hist[i] / max * 18));
        var line = new Polyline
        {
            Points = new PointCollection(pts),
            StrokeThickness = 1.75,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        try
        {
            if (Application.Current.Resources["Brush.Accent"] is Brush b) line.Stroke = b;
        }
        catch { line.Stroke = Brushes.Teal; }
        Spark.Children.Add(line);
    }

    private void TaskList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (TaskList.SelectedItem is not TaskViewModel vm) return;
        if (vm.Kind == TaskKind.Transfer)
        {
            OpenFolderSafely(vm.Dst);
            return;
        }
        new DetailWindow(vm) { Owner = Window.GetWindow(this) }.Show();
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        new NewTaskWindow { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private void Transfer_Click(object sender, RoutedEventArgs e)
    {
        new TransferWindow { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private void PauseAll_Click(object sender, RoutedEventArgs e) => App.Downloads.PauseAll();

    private void ResumeAll_Click(object sender, RoutedEventArgs e) => App.Downloads.ResumeAll();

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TaskViewModel vm })
        {
            if (vm.Kind == TaskKind.Transfer) return; // 传输任务不支持暂停/继续
            App.Downloads.TogglePause(vm);
        }
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TaskViewModel vm }) return;
        if (vm.Kind == TaskKind.Transfer)
        {
            OpenFolderSafely(vm.Dst);
            return;
        }
        App.Downloads.OpenFolder(vm);
    }

    private static void OpenFolderSafely(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (!Directory.Exists(path))
            {
                var parent = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? path;
                var go = MessageBox.Show(
                    $"目标目录不存在（可能已被移动或删除）：\n{path}\n\n是否打开它所在的上层文件夹？",
                    "妙妙小工具", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (go != MessageBoxResult.OK || !Directory.Exists(parent)) return;
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{parent}\"") { UseShellExecute = true });
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TaskViewModel vm }) return;
        var owner = Window.GetWindow(this);
        var msg = vm.Kind == TaskKind.Http
            ? $"确定删除任务「{vm.Name}」？\n\n是：删除任务和已下载的文件\n否：仅删除任务\n取消：什么都不做"
            : $"确定删除任务「{vm.Name}」？（仅移除任务记录，不删除文件）";
        var r = MessageBox.Show(owner, msg, "删除任务", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return;
        App.Downloads.Remove(vm, r == MessageBoxResult.Yes);
    }
}
