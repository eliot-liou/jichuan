using System.Drawing;
using Jichuan.App.Views;

namespace Jichuan.App;

/// <summary>系统托盘图标：双击恢复窗口、右键菜单退出。</summary>
public sealed class TrayService : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _icon;
    private readonly MainWindow _window;

    public TrayService(MainWindow window)
    {
        _window = window;
        Icon icon;
        try
        {
            icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
        }
        catch
        {
            icon = SystemIcons.Application;
        }

        try
        {
            _icon = new System.Windows.Forms.NotifyIcon
            {
                Icon = icon,
                Text = "妙妙小工具 — 下载与本地传输加速器",
                Visible = true
            };

            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("显示主窗口", null, (_, _) => _window.ShowFromTray());
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("暂停全部任务", null, (_, _) => App.Downloads.PauseAll());
            menu.Items.Add("继续全部任务", null, (_, _) => App.Downloads.ResumeAll());
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("退出妙妙小工具", null, (_, _) => _window.ExitApplication());
            _icon.ContextMenuStrip = menu;
            _icon.DoubleClick += (_, _) => _window.ShowFromTray();
        }
        catch
        {
            // 托盘不可用不应阻止程序启动
            _icon = new System.Windows.Forms.NotifyIcon { Visible = false };
        }
    }

    public void ShowBalloon(string title, string text, bool error = false)
    {
        try
        {
            _icon.ShowBalloonTip(4000, title, text,
                error ? System.Windows.Forms.ToolTipIcon.Error : System.Windows.Forms.ToolTipIcon.Info);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        try
        {
            _icon.Visible = false;
            _icon.Dispose();
        }
        catch
        {
        }
    }
}
