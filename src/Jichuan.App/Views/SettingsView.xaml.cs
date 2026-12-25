using System.IO;
using System.Windows;
using System.Windows.Controls;
using Jichuan.App.Services;
using Jichuan.App.Theme;

namespace Jichuan.App.Views;

public partial class SettingsView : UserControl
{
    private bool _initializing = true;

    public SettingsView()
    {
        InitializeComponent();
        ThemeList.ItemsSource = ThemeCatalog.All;
        ThemeList.SelectedItem = ThemeCatalog.Get(ThemeManager.Current);
        DirBox.Text = App.Settings.DownloadDir;
        ThreadsBox.Text = App.Settings.DefaultThreads.ToString();
        SpeedBox.Text = App.Settings.SpeedLimitMB.ToString();
        TraySwitch.IsChecked = App.Settings.MinimizeToTray;
        ResolverBox.Text = App.Settings.ResolverUrl;
        ProxyBox.Text = App.Settings.ProxyUrl;
        FollowSystemSwitch.IsChecked = App.Settings.FollowSystemProxy;
        UpdateFollowSystemHint();
        _initializing = false;
    }

    private void FollowSystem_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.FollowSystemProxy = FollowSystemSwitch.IsChecked == true;
        SettingsService.Save(App.Settings);
        UpdateFollowSystemHint();
    }

    /// <summary>实时显示系统代理状态，让用户确认"跟随系统"能拿到什么。</summary>
    private void UpdateFollowSystemHint()
    {
        var sys = ProxyService.ReadSystemProxy();
        FollowSystemHint.Text = App.Settings.FollowSystemProxy
            ? (sys.Length > 0 ? $"✓ 已跟随系统代理：{sys}" : "⚠ 系统代理当前未开启，下载将直连")
            : (sys.Length > 0 ? $"系统代理当前为 {sys}（勾选后自动跟随）" : "当前系统未开启代理");
    }

    private void Tray_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.MinimizeToTray = TraySwitch.IsChecked == true;
        SettingsService.Save(App.Settings);
        if (App.Settings.MinimizeToTray) MainWindow.Instance.EnsureTray();
    }

    private void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (ThemeList.SelectedItem is not ThemeDefinition def) return;
        ThemeManager.Apply(def.Id);
        App.Settings.Theme = def.Id;
    }

    private void BrowseDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            SelectedPath = Directory.Exists(DirBox.Text) ? DirBox.Text : App.Settings.DownloadDir
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            DirBox.Text = dlg.SelectedPath;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var dir = DirBox.Text.Trim();
        if (!string.IsNullOrEmpty(dir))
        {
            try
            {
                Directory.CreateDirectory(dir);
                App.Settings.DownloadDir = dir;
            }
            catch
            {
            }
        }
        if (int.TryParse(ThreadsBox.Text.Trim(), out int t) && t >= 1 && t <= 64)
            App.Settings.DefaultThreads = t;
        if (int.TryParse(SpeedBox.Text.Trim(), out int sp) && sp >= 0)
            App.Settings.SpeedLimitMB = sp;

        App.Settings.ResolverUrl = ResolverBox.Text.Trim();
        App.Settings.ProxyUrl = ProxyBox.Text.Trim();
        App.Settings.FollowSystemProxy = FollowSystemSwitch.IsChecked == true;
        if (App.Settings.Theme != ThemeManager.Current) App.Settings.Theme = ThemeManager.Current;
        SettingsService.Save(App.Settings);

        SavedHint.Visibility = Visibility.Visible;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => { SavedHint.Visibility = Visibility.Collapsed; timer.Stop(); };
        timer.Start();
    }

    /// <summary>自动检测可用代理：优先读 Windows 系统代理，再试常见本地端口，逐一连通性测试。</summary>
    private async void DetectProxy_Click(object sender, RoutedEventArgs e)
    {
        SavedHint.Visibility = Visibility.Collapsed;
        var candidates = new List<string>();

        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser
                .OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            var enable = key?.GetValue("ProxyEnable") as int? ?? 0;
            var server = key?.GetValue("ProxyServer") as string;
            if (enable == 1 && !string.IsNullOrWhiteSpace(server))
            {
                // 系统代理可能是 "127.0.0.1:7890" 或 "http=...;https=..." 形式
                foreach (var part in server.Split(';'))
                {
                    var kv = part.Split('=');
                    var addr = kv.Length == 2 ? kv[1] : kv[0];
                    addr = addr.Replace("http://", "").Replace("https://", "").Trim();
                    if (!string.IsNullOrWhiteSpace(addr)) candidates.Add(addr);
                }
            }
        }
        catch { }

        candidates.AddRange(new[] { "127.0.0.1:7890", "127.0.0.1:7897", "127.0.0.1:10809", "127.0.0.1:1080", "127.0.0.1:8080" });

        foreach (var c in candidates.Distinct())
        {
            ProxyStatus.Text = $"正在测试 {c} …";
            if (await TestProxyAsync(c))
            {
                ProxyBox.Text = c;
                ProxyStatus.Text = $"✓ 检测到可用代理 {c}，已填入；点下方「保存设置」生效";
                return;
            }
        }
        ProxyStatus.Text = "未检测到可用代理；请确认代理软件已开启，或手动填写后点「保存设置」";
    }

    private static async Task<bool> TestProxyAsync(string proxy)
    {
        try
        {
            var handler = new System.Net.Http.HttpClientHandler
            {
                Proxy = new System.Net.WebProxy("http://" + proxy.Trim()),
                UseProxy = true
            };
            using var h = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
            using var resp = await h.GetAsync("https://www.gstatic.com/generate_204");
            return (int)resp.StatusCode == 204;
        }
        catch
        {
            return false;
        }
    }
}
