using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Jichuan.App.Services;
using Jichuan.Core.Transfer;

namespace Jichuan.App.Views;

public partial class TransferWindow : Window
{
    /// <summary>「选择文件」多选结果；非空时按文件列表传输。</summary>
    private List<string>? _pickedFiles;

    /// <summary>「选择文件夹」结果；_pickedFiles 为空时按整目录传输。</summary>
    private string? _srcDir;

    private string? _dst;

    public TransferWindow()
    {
        InitializeComponent();
        Bar.Value = 0;
        InfoText.Text = "点击来源卡片选择文件夹或文件（可多选）；开始后任务进入主界面列表实时显示进度，关闭本窗口不影响传输。";
    }

    // ── 来源卡片：点击弹出主题化菜单（文件可多选 / 文件夹）──
    private void SrcCard_Click(object sender, MouseButtonEventArgs e)
    {
        // 注意：MenuButton 不再自绑 Click（否则与下面的 popup 关闭逻辑叠加，点一次会弹两次对话框）
        var miFiles = MenuButton("选择文件（可多选）");
        var miFolder = MenuButton("选择文件夹");
        var panel = new StackPanel();
        panel.Children.Add(miFiles);
        panel.Children.Add(miFolder);

        var border = new Border
        {
            Background = (System.Windows.Media.Brush)FindResource("Brush.Surface"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("Brush.Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(5),
            Margin = new Thickness(6),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = System.Windows.Media.Color.FromRgb(0x0F, 0x17, 0x2A),
                ShadowDepth = 1,
                Direction = 270,
                BlurRadius = 10,
                Opacity = 0.16
            },
            Child = panel
        };

        var popup = new System.Windows.Controls.Primitives.Popup
        {
            AllowsTransparency = true,
            StaysOpen = false,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            Child = border
        };
        miFiles.Click += (_, _) => { popup.IsOpen = false; PickSourceFiles(); };
        miFolder.Click += (_, _) => { popup.IsOpen = false; PickSourceFolder(); };
        popup.IsOpen = true;
    }

    private static Button MenuButton(string header) =>
        new() { Content = header, Style = (Style)Application.Current.FindResource("MenuBtn") };

    private void PickSourceFiles()
    {
        var picked = PickPathDialog.Show(new System.Windows.Interop.WindowInteropHelper(this).Handle,
            "选择要传输的文件（可多选）", PickPathDialog.Mode.Files, multiSelect: true, _srcDir);
        if (picked == null)
        {
            // 用户取消不提示；真正失败要让人看得见，否则表现为「点了没反应」
            if (PickPathDialog.LastError != null)
                StatusText.Text = $"无法打开文件选择框：{PickPathDialog.LastError}";
            return;
        }

        _pickedFiles = picked;
        _srcDir = null;
        long total = 0;
        picked.ForEach(f => { try { total += new FileInfo(f).Length; } catch { } });
        SetSourceCard(picked[0], $"{picked.Count} 个文件 · 共 {TaskViewModel.FormatSize(total)}");
    }

    private void PickSourceFolder()
    {
        var picked = PickPathDialog.Show(new System.Windows.Interop.WindowInteropHelper(this).Handle,
            "选择要传输的文件夹", PickPathDialog.Mode.Folders, multiSelect: false, _srcDir);
        if (picked is not { Count: > 0 })
        {
            if (PickPathDialog.LastError != null)
                StatusText.Text = $"无法打开文件夹选择框：{PickPathDialog.LastError}";
            return;
        }

        _srcDir = picked[0];
        _pickedFiles = null;
        int files;
        long total = 0;
        try
        {
            files = 0;
            foreach (var f in Directory.EnumerateFiles(_srcDir, "*", SearchOption.AllDirectories))
            {
                files++;
                try { total += new FileInfo(f).Length; } catch { }
            }
        }
        catch { files = 0; }
        SetSourceCard(_srcDir, $"{files} 个文件 · 共 {TaskViewModel.FormatSize(total)}");
    }

    /// <summary>回显来源卡片：盘符徽标 + 路径 + 统计（同 Electron 来源卡更新）。</summary>
    private void SetSourceCard(string path, string meta)
    {
        SrcLbl.Text = "来源（点击卡片可重新选择）";
        SrcDrvText.Text = DriveBadge(path);
        SrcPath.Text = path;
        SrcPath.ToolTip = path;
        SrcMeta.Text = meta + (_dst == null ? " · 请点击右侧卡片选择目标文件夹" : "");
        StatusText.Text = "";
        if (_dst != null) UpdateDstSpace();
    }

    // ── 目标卡片：直接弹文件夹对话框（Electron chooseDir 同款） ──
    private void DstCard_Click(object sender, MouseButtonEventArgs e)
    {
        var picked = PickPathDialog.Show(new System.Windows.Interop.WindowInteropHelper(this).Handle,
            "选择目标文件夹", PickPathDialog.Mode.Folders, multiSelect: false, _dst);
        if (picked is not { Count: > 0 })
        {
            if (PickPathDialog.LastError != null)
                StatusText.Text = $"无法打开文件夹选择框：{PickPathDialog.LastError}";
            return;
        }

        _dst = picked[0];
        DstLbl.Text = "目标（点击卡片可重新选择）";
        DstDrvText.Text = DriveBadge(_dst);
        DstPath.Text = _dst;
        DstPath.ToolTip = _dst;
        UpdateDstSpace();
        StatusText.Text = "";
        if (_pickedFiles != null || _srcDir != null) ReShowSourceMeta();
    }

    private void UpdateDstSpace()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(_dst!)!);
            if (drive.IsReady)
                DstMeta.Text = $"可用空间 {TaskViewModel.FormatSize(drive.AvailableFreeSpace)}";
            else
                DstMeta.Text = "";
        }
        catch { DstMeta.Text = ""; }
    }

    private void ReShowSourceMeta()
    {
        var (files, _) = ResolveSource();
        if (files == null) return;
        long total = 0;
        files.ForEach(f => { try { total += new FileInfo(f).Length; } catch { } });
        SrcMeta.Text = $"{files.Count} 个文件 · 共 {TaskViewModel.FormatSize(total)}";
    }

    private static string DriveBadge(string path)
    {
        var root = Path.GetPathRoot(path);
        return string.IsNullOrEmpty(root) ? "?" : root.TrimEnd(':', '\\', '/').ToUpperInvariant();
    }

    private void Conflict_Changed(object sender, SelectionChangedEventArgs e)
    {
        // 选中即生效，无需额外处理
    }

    /// <summary>解析当前来源：多选文件列表 / 整个文件夹（递归）。</summary>
    private (List<string>? files, string label) ResolveSource()
    {
        if (_pickedFiles is { Count: > 0 })
            return (_pickedFiles, $"{_pickedFiles.Count} 个文件");
        if (_srcDir != null && Directory.Exists(_srcDir))
            return (Directory.EnumerateFiles(_srcDir, "*", SearchOption.AllDirectories).ToList(), _srcDir);
        return (null, "");
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        var dst = _dst;
        var (files, _) = ResolveSource();
        if (files is not { Count: > 0 })
        {
            StatusText.Text = "来源不存在：请点击来源卡片选择文件或文件夹";
            return;
        }
        if (string.IsNullOrEmpty(dst))
        {
            StatusText.Text = "请点击目标卡片选择目标文件夹";
            return;
        }

        try { Directory.CreateDirectory(dst); }
        catch (Exception ex)
        {
            StatusText.Text = $"无法创建目标目录：{ex.Message}";
            return;
        }

        try
        {
            var policy = ConflictBox.SelectedIndex switch
            {
                1 => ConflictPolicy.Skip,
                2 => ConflictPolicy.Rename,
                _ => ConflictPolicy.Overwrite
            };
            var move = MoveSwitch.IsChecked == true;

            TransferJob job;
            string name;
            string srcDisplay;
            if (_pickedFiles != null && files.Count == 1)
            {
                // 单文件：直接放进目标目录（不套子文件夹）
                var srcFile = files[0];
                var destPath = Path.Combine(dst, Path.GetFileName(srcFile));
                if (string.Equals(Path.GetFullPath(destPath), Path.GetFullPath(srcFile),
                        StringComparison.OrdinalIgnoreCase))
                {
                    StatusText.Text = "目标文件与来源是同一个文件，无需传输";
                    return;
                }
                job = TransferJobFactory.CreateFromFiles(files, dst);
                name = Path.GetFileName(srcFile);
                srcDisplay = srcFile;
            }
            else if (_pickedFiles != null)
            {
                // 多选文件：平铺进目标目录
                job = TransferJobFactory.CreateFromFiles(files, dst);
                name = $"{Path.GetFileName(files[0])} 等 {files.Count} 个文件";
                srcDisplay = string.Join("|", files);
            }
            else
            {
                // 整个文件夹：目标下建同名子文件夹，保目录结构
                var src = _srcDir!;
                var folderName = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var destRoot = Path.Combine(dst, folderName);
                var srcFull = Path.GetFullPath(src);
                var destFull = Path.GetFullPath(destRoot);
                if (destFull.Equals(srcFull, StringComparison.OrdinalIgnoreCase) ||
                    destFull.StartsWith(srcFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    StatusText.Text = "目标不能是源文件夹本身或它的子目录（会无限嵌套）";
                    return;
                }
                job = TransferJobFactory.CreateFromDirectory(src, destRoot, policy, move);
                name = $"{folderName}（{job.Items.Count} 个文件）";
                srcDisplay = src;
            }

            job.Policy = policy;
            job.Move = move;
            job.Verify = VerifySwitch.IsChecked == true;

            App.Downloads.StartTransferTask(job, name, srcDisplay);
            Close();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"出错：{ex.Message}";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
