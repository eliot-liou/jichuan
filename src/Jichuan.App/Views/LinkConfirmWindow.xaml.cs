using System.Windows;
using Jichuan.App.Services;

namespace Jichuan.App.Views;

/// <summary>
/// 链接识别确认窗：粘贴链接后先展示「平台 / 内容类型 / 代理状态」，
/// 由用户选择以 GIF 还是视频方式下载（Choice: "gif" | "video" | null=取消）。
/// </summary>
public partial class LinkConfirmWindow : Window
{
    public string? Choice { get; private set; }

    public LinkConfirmWindow(string platform, string kindText,
        bool showVideoButton, string gifButtonText = "下载为 GIF")
    {
        InitializeComponent();
        PlatformText.Text = platform;
        KindText.Text = kindText;
        GifBtn.Content = gifButtonText;
        VideoBtn.Visibility = showVideoButton ? Visibility.Visible : Visibility.Collapsed;

        var proxy = ProxyService.GetEffective();
        if (proxy.Length > 0)
        {
            ProxyDot.Fill = FindRes("Brush.Ok");
            ProxyText.Text = $"需要代理访问 · 已配置 {proxy}，可直接下载";
        }
        else
        {
            ProxyDot.Fill = System.Windows.Media.Brushes.Orange;
            ProxyText.Text = "该站点需要代理访问 · 当前未配置代理，可能无法连接（请到「设置」里配置）";
        }
    }

    private static System.Windows.Media.Brush FindRes(string key)
    {
        try { return (System.Windows.Media.Brush)Application.Current.Resources[key]!; }
        catch { return System.Windows.Media.Brushes.Green; }
    }

    private void Gif_Click(object sender, RoutedEventArgs e) { Choice = "gif"; Close(); }
    private void Video_Click(object sender, RoutedEventArgs e) { Choice = "video"; Close(); }
    private void Cancel_Click(object sender, RoutedEventArgs e) { Choice = null; Close(); }
}
