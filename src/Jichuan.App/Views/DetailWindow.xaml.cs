using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Jichuan.App.Services;
using Jichuan.Core.Http;

namespace Jichuan.App.Views;

public partial class DetailWindow : Window
{
    private const int CellCount = 16;
    private readonly TaskViewModel _vm;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly List<(Border Box, TextBlock Label)> _cells = new();
    private readonly Brush _brushDone;
    private readonly Brush _brushPartial;
    private readonly Brush _brushPending;
    private readonly Brush _brushText;

    public DetailWindow(TaskViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        _brushDone = (Brush)FindResource("Brush.Primary");
        _brushPartial = new SolidColorBrush(Color.FromArgb(0x88, 0x24, 0x57, 0xF5));
        _brushPending = (Brush)FindResource("Brush.Line");
        _brushText = (Brush)FindResource("Brush.Text");

        BuildCells();

        // 已完成任务（从磁盘恢复）打开详情时补算 SHA-256
        if (_vm.Kind == TaskKind.Http && _vm.HttpStatus == DownloadStatus.Completed && string.IsNullOrEmpty(_vm.Sha256))
        {
            _vm.Sha256 = "计算中…";
            var savePath = _vm.Job?.SavePath;
            _ = Task.Run(() =>
            {
                try
                {
                    if (savePath == null || !File.Exists(savePath)) { _vm.Sha256 = null; return; }
                    using var fs = File.OpenRead(savePath);
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    _vm.Sha256 = Convert.ToHexString(sha.ComputeHash(fs));
                }
                catch { _vm.Sha256 = null; }
            });
        }

        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Loaded += (_, _) => Refresh();
        Closed += (_, _) => _timer.Stop();
        Refresh();
    }

    private void BuildCells()
    {
        CellsPanel.Children.Clear();
        _cells.Clear();
        for (int i = 0; i < CellCount; i++)
        {
            var label = new TextBlock
            {
                Text = (i + 1).ToString("00"),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var box = new Border
            {
                Width = 44,
                Height = 30,
                Margin = new Thickness(0, 0, 6, 6),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                BorderBrush = _brushPending,
                Background = _brushPending,
                Child = label
            };
            _cells.Add((box, label));
            CellsPanel.Children.Add(box);
        }
    }

    private void Refresh()
    {
        if (_vm.Kind == TaskKind.Bt && _vm.BtEngine?.Store != null)
        {
            var store = _vm.BtEngine.Store;
            int pieces = store.PieceCount;
            for (int c = 0; c < CellCount; c++)
            {
                int start = (int)((long)pieces * c / CellCount);
                int end = (int)((long)pieces * (c + 1) / CellCount);
                int have = 0;
                for (int p = start; p < end; p++) if (store.Have[p]) have++;
                double frac = end > start ? (double)have / (end - start) : 0;
                SetCell(c, frac);
            }
        }
        else if (_vm.Job?.Segments.Count > 0)
        {
            var segs = _vm.Job.Segments;
            for (int c = 0; c < CellCount; c++)
            {
                int start = (int)((long)segs.Count * c / CellCount);
                int end = (int)((long)segs.Count * (c + 1) / CellCount);
                double frac = 0;
                if (end > start)
                {
                    double sum = 0;
                    for (int s = start; s < end; s++)
                    {
                        var seg = segs[s];
                        sum += seg.Length > 0 ? Math.Min(1.0, (double)seg.Done / seg.Length) : 0;
                    }
                    frac = sum / (end - start);
                }
                SetCell(c, frac);
            }
        }
        else
        {
            for (int c = 0; c < CellCount; c++) SetCell(c, _vm.Fraction);
        }

        Chart.Values = _vm.SpeedHistory.ToArray();
        PauseBtn.Content = _vm.StatusText == "出错" ? "重试" : (_vm.IsPaused ? "继续" : "暂停");
    }

    private void SetCell(int index, double fraction)
    {
        var (box, label) = _cells[index];
        if (fraction >= 0.999)
        {
            box.Background = _brushDone;
            box.BorderBrush = _brushDone;
            label.Foreground = Brushes.White;
        }
        else if (fraction > 0.001)
        {
            box.Background = _brushPartial;
            box.BorderBrush = _brushDone;
            label.Foreground = _brushText;
        }
        else
        {
            box.Background = _brushPending;
            box.BorderBrush = _brushPending;
            label.Foreground = _brushText;
        }
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        App.Downloads.TogglePause(_vm);
        Refresh();
    }

    /// <summary>把已下载的文件送进格式转换窗口（对标 Filee 的「转格式」入口）。</summary>
    private void Convert_Click(object sender, RoutedEventArgs e)
    {
        var files = new List<string>();
        var jobPath = _vm.Job?.SavePath;
        if (!string.IsNullOrEmpty(jobPath) && File.Exists(jobPath)) files.Add(jobPath);
        if (files.Count == 0 && !string.IsNullOrEmpty(_vm.SaveDir) && !string.IsNullOrEmpty(_vm.Name))
        {
            var guess = System.IO.Path.Combine(_vm.SaveDir, _vm.Name);
            if (File.Exists(guess)) files.Add(guess);
        }
        if (files.Count == 0)
        {
            MessageBox.Show(this, "该任务没有已下载的文件，无法转换格式。", "格式转换",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        MainWindow.Instance.OpenConvert(files);
    }

    private void Folder_Click(object sender, RoutedEventArgs e) => App.Downloads.OpenFolder(_vm);

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        App.Downloads.Remove(_vm);
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
