using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Jichuan.App.Mvvm;
using Jichuan.App.Services;
using Jichuan.Core.Media;

namespace Jichuan.App.Views;

/// <summary>
/// 格式转换窗口（对标 Filee 的拖拽转换）：
/// 拖入本地文件 / 选择文件 → 选目标格式与画质预设 → 批量转换。
/// 全部走内嵌 ffmpeg，离线完成，不上传任何数据。
/// </summary>
public partial class ConvertWindow : Window
{
    public sealed class ConvertItem : ObservableObject
    {
        public string Path { get; init; } = "";
        public string Name => System.IO.Path.GetFileName(Path);
        public string SizeText { get; init; } = "";
        public MediaKind Kind { get; init; }
        public string KindText => Kind switch
        {
            MediaKind.Image => "图片",
            MediaKind.Animated => "动图",
            MediaKind.Video => "视频",
            MediaKind.Audio => "音频",
            _ => "未知"
        };
        public MediaInfo? Info { get; init; }

        private string _status = "待转换";
        public string Status
        {
            get => _status;
            set => Set(ref _status, value);
        }

        private double _percent;
        public double Percent
        {
            get => _percent;
            set => Set(ref _percent, value);
        }

        private bool _done;
        public bool Done
        {
            get => _done;
            set => Set(ref _done, value);
        }
    }

    public ObservableCollection<ConvertItem> Items { get; } = new();

    private ConvertTarget? _target;
    private ConvertOptions _options = new();
    private CancellationTokenSource? _cts;
    private bool _refreshing;
    private bool _targetTouched;

    public ConvertWindow()
    {
        InitializeComponent();
        FileList.ItemsSource = Items;
        PresetBox.ItemsSource = FormatConverter.Presets;
        PresetBox.SelectedIndex = 1;
        PresetBox.SelectionChanged += (_, _) => ApplyPreset();
        OutputDirBox.Text = App.Settings.DownloadDir;
        RefreshTargets();
        UpdateEmptyHint();
    }

    /// <summary>预置文件（从任务详情「转换格式」进入）。</summary>
    public void AddFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths) AddFile(p);
    }

    private void AddFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            if (Items.Any(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase))) return;
            var kind = FormatConverter.KindOf(path);
            if (kind == null) return;
            var info = FormatConverter.Probe(path);
            var size = new FileInfo(path).Length;
            Items.Add(new ConvertItem
            {
                Path = path,
                Kind = kind.Value,
                SizeText = TaskViewModel.FormatSize(size),
                Info = info
            });
            RefreshTargets();
            UpdateEmptyHint();
        }
        catch
        {
        }
    }

    /// <summary>空态提示：有文件时隐藏。</summary>
    private void UpdateEmptyHint()
    {
        EmptyHint.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 目标格式随输入类型变化（静态图片→静态图片/视频；动图→静态图片/视频；视频→视频/音频；音频→音频）。
    /// 混合类型时取所有文件类型的并集，保持目录原始顺序。
    /// </summary>
    private void RefreshTargets()
    {
        var kinds = Items.Select(i => i.Kind).Distinct().ToList();
        List<ConvertTarget> targets;
        if (kinds.Count == 0)
        {
            targets = FormatConverter.Targets.ToList();
        }
        else
        {
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in kinds)
                foreach (var t in FormatConverter.TargetsFor(k))
                    allowed.Add(t.Key);
            targets = FormatConverter.Targets.Where(t => allowed.Contains(t.Key)).ToList();
        }

        // 默认目标 = 能兼容最多待转换文件的那个（混合类型时不会一上来就跳过一整类文件）
        int best = 0, bestCount = -1;
        for (int i = 0; i < targets.Count; i++)
        {
            int c = Items.Count(it => FormatConverter.TargetsFor(it.Kind).Any(t => t.Key == targets[i].Key));
            if (c > bestCount) { bestCount = c; best = i; }
        }

        var keep = _target?.Key;
        _refreshing = true;
        try
        {
            FormatBox.ItemsSource = null;
            FormatBox.ItemsSource = targets;
            int idx = _targetTouched && keep != null ? targets.FindIndex(t => t.Key == keep) : -1;
            if (idx < 0) idx = Items.Count == 0 ? 0 : best;
            FormatBox.SelectedIndex = idx;
            _target = FormatBox.SelectedItem as ConvertTarget ?? targets.FirstOrDefault();
        }
        finally
        {
            _refreshing = false;
        }
        UpdateSummary();
    }

    private void FormatBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _target = FormatBox.SelectedItem as ConvertTarget;
        if (!_refreshing) _targetTouched = true;
        UpdateSummary();
    }

    private void ApplyPreset()
    {
        if (PresetBox.SelectedItem is QualityPreset p)
        {
            _options = p.Options.Clone();
            UpdateSummary();
        }
    }

    private void UpdateSummary()
    {
        if (_target == null) { HintText.Text = "请先添加文件"; return; }
        var kindText = _target.Kind switch
        {
            MediaKind.Image => "图片",
            MediaKind.Video => "视频",
            _ => "音频"
        };
        string tail = "";
        if (Items.Count > 0)
        {
            int skip = Items.Count(i => !FormatConverter.TargetsFor(i.Kind).Any(t => t.Key == _target.Key));
            tail = skip == 0
                ? $" · 待转换 {Items.Count} 个文件"
                : $" · 待转换 {Items.Count - skip} 个（{skip} 个类型不匹配将跳过）";
        }
        HintText.Text = $"输出 {kindText} · {_target.Label}（{_target.Ext}） · {_target.Description} · " +
                       $"画质 {_options.Crf} · 音频 {_options.AudioBitrateKbps}kbps" + tail;
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "媒体文件|*.mp4;*.mkv;*.webm;*.mov;*.avi;*.flv;*.wmv;*.ts;*.m2ts;*.3gp;*.mp3;*.m4a;*.aac;*.flac;*.wav;*.ogg;*.opus;*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.tiff;*.tif;*.gif;*.avif;*.qoi;*.ico|所有文件 (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) != true) return;
        foreach (var f in dlg.FileNames) AddFile(f);
    }

    private void RemoveItem_Click(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is ConvertItem item) Items.Remove(item);
        RefreshTargets();
        UpdateEmptyHint();
    }

    private void ClearItems_Click(object sender, RoutedEventArgs e)
    {
        Items.Clear();
        RefreshTargets();
        UpdateEmptyHint();
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            SelectedPath = Directory.Exists(OutputDirBox.Text) ? OutputDirBox.Text : App.Settings.DownloadDir
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            OutputDirBox.Text = dlg.SelectedPath;
    }

    private void OpenOutput_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = OutputDirBox.Text.Trim();
            if (Directory.Exists(dir))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                { UseShellExecute = true });
        }
        catch { }
    }

    // ── 拖拽放入文件 ──
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var f in files)
            {
                if (Directory.Exists(f))
                {
                    foreach (var sub in Directory.EnumerateFiles(f, "*", SearchOption.TopDirectoryOnly))
                        AddFile(sub);
                }
                else AddFile(f);
            }
        }
    }

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null || _target == null || Items.Count == 0) return;
        var dir = OutputDirBox.Text.Trim();
        if (string.IsNullOrEmpty(dir)) dir = App.Settings.DownloadDir;
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) { HintText.Text = "无法创建输出目录：" + ex.Message; return; }
        App.Settings.DownloadDir = dir;

        _cts = new CancellationTokenSource();
        ConvertBtn.IsEnabled = false;
        CancelBtn.IsEnabled = true;
        int ok = 0, fail = 0, skip = 0;

        foreach (var item in Items.ToList())
        {
            if (_cts.IsCancellationRequested) break;

            // 混合类型批量时，跳过源类型不支持该目标格式的项
            if (!FormatConverter.TargetsFor(item.Kind).Any(t => t.Key == _target.Key))
            {
                skip++;
                item.Status = $"不支持从{item.KindText}转换为 {_target.Label}";
                item.Done = false;
                continue;
            }

            item.Status = "转换中…";
            item.Percent = 0;
            item.Done = false;

            var progress = new Progress<double>(p => item.Percent = p);
            var res = await FormatConverter.ConvertAsync(
                item.Path, _target, dir, _options, progress, _cts.Token);

            if (res.Success)
            {
                ok++;
                item.Status = "完成 · " + Path.GetFileName(res.OutputPath);
                item.Percent = 100;
                item.Done = true;
            }
            else
            {
                fail++;
                item.Status = res.Error ?? "转换失败";
            }
            UpdateSummary();
        }

        _cts.Dispose();
        _cts = null;
        ConvertBtn.IsEnabled = true;
        CancelBtn.IsEnabled = false;
        var parts = new List<string> { $"成功 {ok} 个" };
        if (fail > 0) parts.Add($"失败 {fail} 个");
        if (skip > 0) parts.Add($"跳过 {skip} 个（类型不匹配）");
        HintText.Text = $"转换完成：{string.Join("，", parts)}（输出目录 {dir}）";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
    }
}
