using System.IO;
using System.Windows;
using Jichuan.App.Services;

namespace Jichuan.App.Views;

public partial class NewTaskWindow : Window
{
    public NewTaskWindow()
    {
        InitializeComponent();
        DirBox.Text = App.Settings.DownloadDir;
        ThreadsBox.Text = App.Settings.DefaultThreads.ToString();
        Loaded += (_, _) => { UrlBox.Focus(); UrlBox.SelectAll(); };
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            SelectedPath = Directory.Exists(DirBox.Text) ? DirBox.Text : App.Settings.DownloadDir
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            DirBox.Text = dlg.SelectedPath;
    }

    private void PickTorrent_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "BitTorrent 种子 (*.torrent)|*.torrent|所有文件 (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() != true) return;

        var dir = DirBox.Text.Trim();
        if (string.IsNullOrEmpty(dir)) dir = App.Settings.DownloadDir;
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) { ErrorText.Text = $"无法创建目录：{ex.Message}"; return; }

        foreach (var file in dlg.FileNames)
        {
            try
            {
                App.Downloads.AddTorrent(File.ReadAllBytes(file), Path.GetFileName(file), dir);
            }
            catch (Exception ex)
            {
                ErrorText.Text = $"无法读取种子文件：{ex.Message}";
                return;
            }
        }
        TorrentHint.Text = $"已添加 {dlg.FileNames.Length} 个种子任务";
    }

    private bool _busy;

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var parsed = NetdiskLinkRouter.ParseShareText(UrlBox.Text);
        if (parsed.Urls.Count == 0)
        {
            ErrorText.Text = "没有识别到网址，请粘贴下载链接、磁力链接或网盘分享文本";
            return;
        }

        var dir = DirBox.Text.Trim();
        if (string.IsNullOrEmpty(dir)) dir = App.Settings.DownloadDir;
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) { ErrorText.Text = $"无法创建目录：{ex.Message}"; return; }

        if (!int.TryParse(ThreadsBox.Text.Trim(), out int threads) || threads < 1 || threads > 64)
            threads = 16;

        // 下载后转格式（空 = 不转换）
        var convertTo = (ConvertBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "";

        var shares = new List<string>();
        var notices = new List<string>();
        int queued = 0;

        foreach (var url in parsed.Urls)
        {
            if (url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
            {
                App.Downloads.AddMagnet(url, dir);
                queued++;
                continue;
            }

            var route = NetdiskLinkRouter.Route(url);
            if (route == NetdiskRoute.BaiduShare)
            {
                shares.Add(url);
                continue;
            }

            // X/Twitter 媒体链接（含 /photo/N）：类型即结果，无弹窗——
            // 自动识别：动图→转 GIF、图片→原图、纯视频→MP4
            // 手动「GIF 动图」：一律转 .gif；手动「视频」：一律保留 mp4
            if (XMediaResolver.Matches(url))
            {
                var type = TaskTypeBox.SelectedItem is System.Windows.Controls.ComboBoxItem xt
                    ? xt.Tag?.ToString() : "auto";
                var xmedia = await XMediaResolver.ResolveAsync(
                    url, ProxyService.GetEffective(), CancellationToken.None);
                if (xmedia != null)
                {
                    var isPhoto = xmedia.Kind == "photo";
                    // 类型即结果：手动 GIF→一律转 .gif；手动视频→一律 mp4；自动→动图转 GIF、视频保留 mp4
                    var wantGif = !isPhoto &&
                                  (type == "gif" || (type == "auto" && xmedia.Kind == "animated_gif"));
                    App.Downloads.AddUrlWithQuality(xmedia.Url, dir, threads,
                        wantGif ? "gif" : null, xmedia.Name, wantGif ? null : convertTo);
                    queued++;
                    continue;
                }
                // 解析失败（受限推文/网络问题）→ 落到下方视频引擎流程
            }

            // 视频站点：走 yt-dlp 引擎（YouTube/Ins/Threads/TikTok/X/B站）
            if (YtDlpService.IsVideoUrl(url))
            {
                var type = TaskTypeBox.SelectedItem is System.Windows.Controls.ComboBoxItem tb
                    ? tb.Tag?.ToString() : "auto";
                // 自动识别：先弹识别确认窗，由用户选 GIF / 视频
                if (type == "auto")
                {
                    var dlg = new LinkConfirmWindow(DescribePlatform(url),
                        "在线视频。注意：X (Twitter) 等平台的「GIF」实为 MP4 视频，可选下载后自动转成 .gif",
                        showVideoButton: true);
                    dlg.ShowDialog();
                    if (dlg.Choice == null) continue; // 取消：跳过该链接
                    if (dlg.Choice != "gif")
                    {
                        var q = (QualityBox.SelectedItem is System.Windows.Controls.ComboBoxItem qi
                            ? qi.Tag?.ToString() : null) ?? "orig";
                        App.Downloads.AddVideoTask(url, dir, q, convertTo);
                        queued++;
                        continue;
                    }
                }
                else if (type == "video")
                {
                    App.Downloads.AddVideoTask(url, dir,
                        (QualityBox.SelectedItem is System.Windows.Controls.ComboBoxItem qv
                            ? qv.Tag?.ToString() : null) ?? "orig", convertTo);
                    queued++;
                    continue;
                }
                // type == "gif"：用户已明确要 GIF，不再询问
                App.Downloads.AddVideoTask(url, dir, "gif");
                queued++;
                continue;
            }

            // GIF 页面（Giphy/Tenor/Imgur/Reddit/微博）：先解析出 .gif 直链再走普通下载
            if (GifResolver.IsGifPageUrl(url))
            {
                // 自动识别 / 视频类型：先弹识别确认窗（该类页面只会产出 GIF）
                if (TaskTypeBox.SelectedItem is not System.Windows.Controls.ComboBoxItem tb2 ||
                    tb2.Tag?.ToString() != "gif")
                {
                    var gdlg = new LinkConfirmWindow(DescribePlatform(url),
                        "动图页面 · 将自动解析出页面里的 .gif 直链下载（保持原 GIF 格式）",
                        showVideoButton: false, gifButtonText: "解析并下载 GIF");
                    gdlg.ShowDialog();
                    if (gdlg.Choice == null) continue; // 取消：跳过该链接
                }

                _busy = true;
                if (sender is System.Windows.Controls.Button gifBtn1) gifBtn1.IsEnabled = false;
                ErrorText.Text = "正在解析 GIF 页面…";
                try
                {
                    var gifUrl = await GifResolver.ResolveAsync(url, ProxyService.GetEffective(), CancellationToken.None);
                    App.Downloads.AddPlainUrl(gifUrl, dir, threads, convertTo);
                    queued++;
                }
                catch (Exception ex)
                {
                    notices.Add("GIF 解析失败：" + ex.Message);
                }
                finally
                {
                    ErrorText.Text = "";
                    _busy = false;
                    if (sender is System.Windows.Controls.Button gifBtn2) gifBtn2.IsEnabled = true;
                }
                continue;
            }

            if (route == NetdiskRoute.OtherNetdiskShare)
            {
                notices.Add("该网盘分享链接需要账号登录解析，本版本不提供账号功能：" + url +
                            "\n请在该网盘客户端/网页复制「文件直链」后粘贴，即可由本工具加速。");
                continue;
            }

            App.Downloads.AddPlainUrl(url, dir, threads, convertTo);
            queued++;
        }

        if (shares.Count > 0)
        {
            _busy = true;
            if (sender is System.Windows.Controls.Button startBtn) startBtn.IsEnabled = false;
            ErrorText.Text = "正在调用网盘解析服务…";
            foreach (var shareUrl in shares)
            {
                if (!ThirdPartyResolver.IsConfigured)
                {
                    notices.Add("尚未配置「网盘解析服务」，无法做无登录加速。已改为交给本机百度网盘客户端下载。" +
                                "\n如需加速：在「设置」里填入你的第三方解析服务地址（POST {url,pwd}，返回 JSON 含 dlink/url）。");
                    var handoff = BaiduClientHandoff.Open(shareUrl);
                    notices.Add(handoff.Message);
                    continue;
                }
                try
                {
                    var resolved = await ThirdPartyResolver.ResolveAsync(
                        shareUrl, parsed.Pwd, App.Settings.ResolverUrl, CancellationToken.None);
                    App.Downloads.AddUrlWithHeaders(resolved.Url,
                        new Dictionary<string, string>(), resolved.Name ?? "netdisk-file", dir);
                    queued++;
                }
                catch (Exception ex)
                {
                    notices.Add("解析服务失败：" + ex.Message + "\n已改为交给本机百度网盘客户端下载。");
                    var handoff = BaiduClientHandoff.Open(shareUrl);
                    notices.Add(handoff.Message);
                }
            }
            _busy = false;
            if (sender is System.Windows.Controls.Button startBtn2) startBtn2.IsEnabled = true;
        }

        if (notices.Count > 0)
        {
            MessageBox.Show(string.Join("\n\n", notices), "网盘链接处理",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }

        if (queued > 0) App.Settings.DownloadDir = dir;
        Close();
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>识别链接所属平台（用于识别确认窗展示）。</summary>
    private static string DescribePlatform(string url)
    {
        var host = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : "";
        if (host == "x.com" || host.EndsWith(".x.com") || host.Contains("twitter")) return "X (Twitter)";
        if (host.Contains("youtube") || host == "youtu.be") return "YouTube";
        if (host.Contains("bilibili") || host == "b23.tv") return "哔哩哔哩";
        if (host.Contains("instagram")) return "Instagram";
        if (host.Contains("threads")) return "Threads";
        if (host.Contains("tiktok")) return "TikTok";
        if (host.Contains("giphy")) return "Giphy";
        if (host.Contains("tenor")) return "Tenor";
        if (host.Contains("imgur")) return "Imgur";
        if (host.Contains("redd")) return "Reddit";
        if (host.Contains("weibo") || host.Contains("sinaimg")) return "微博";
        return host.Length == 0 ? "未知站点" : host;
    }
}
