using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Jichuan.DialogProbe;

/// <summary>
/// 端到端验证：按修复后的封送方式真正弹出「选择文件」对话框，
/// 再由后台线程自动关闭它，确认对话框确实能打开（Show 返回取消码而非错误码）。
/// </summary>
internal static class ShowProbe
{
    private const uint WM_CLOSE = 0x0010;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private static IntPtr FindDialogByTitle(string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            var cls = new StringBuilder(256);
            GetClassName(h, cls, 256);
            if (cls.ToString() != "#32770") return true;
            var txt = new StringBuilder(512);
            GetWindowText(h, txt, 512);
            if (txt.ToString().Contains(title, StringComparison.Ordinal))
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    [STAThread]
    public static int Run(bool filesMode)
    {
        string title = filesMode ? "E2E文件选择" : "E2E文件夹选择";
        int bad = 0;

        var closer = new Thread(() =>
        {
            var sw = Stopwatch.StartNew();
            IntPtr hwnd = IntPtr.Zero;
            while (sw.ElapsedMilliseconds < 15000)
            {
                hwnd = FindDialogByTitle(title);
                if (hwnd != IntPtr.Zero) break;
                Thread.Sleep(200);
            }
            if (hwnd == IntPtr.Zero)
            {
                Console.WriteLine("  ✗ 15 秒内没有找到对话框窗口（对话框没弹出来）");
                return;
            }
            Thread.Sleep(600);   // 让对话框完成初始化
            PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            Console.WriteLine("  ✓ 对话框窗口已出现并被自动关闭");
        })
        { IsBackground = true };
        closer.Start();

        var dlg = (Fixed.IFileOpenDialog)new Fixed.FileOpenDialogRCW();
        try
        {
            dlg.GetOptions(out uint fos);
            fos |= 0x40 | 0x800 | 0x8000 | 0x2000000;      // FORCEFILESYSTEM|PATHMUSTEXIST|NOREADONLYRETURN|DONTADDTORECENT
            if (!filesMode) fos |= 0x20;                    // PICKFOLDERS
            else fos |= 0x200;                              // ALLOWMULTISELECT
            dlg.SetOptions(fos);
            dlg.SetTitle(title);
            dlg.SetOkButtonLabel(filesMode ? "打开" : "选择文件夹");

            if (filesMode)
            {
                int hr = dlg.SetFileTypes(1, new[]
                {
                    new Fixed.COMDLG_FILTERSPEC { pszName = "所有文件", pszSpec = "*.*" }
                });
                Console.WriteLine($"  SetFileTypes hr=0x{hr:X8}");
                if (hr != 0) bad++;
                dlg.SetFileTypeIndex(1);
            }

            int shown = dlg.Show(IntPtr.Zero);
            bool cancelled = shown == unchecked((int)0x800704C7);
            Console.WriteLine($"  Show 返回 hr=0x{shown:X8} → {(cancelled ? "用户取消（说明对话框正常打开过）" : "异常")}");
            if (!cancelled) bad++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ✗ 异常：{ex.GetType().Name} {ex.Message}");
            bad++;
        }
        finally
        {
            try { Marshal.ReleaseComObject(dlg); } catch { }
        }

        closer.Join(3000);
        return bad;
    }
}
