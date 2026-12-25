using System.Runtime.InteropServices;

namespace Jichuan.DialogProbe;

/// <summary>
/// 验证 GetDisplayName 的 IntPtr + FreeCoTaskMem 路径读取是否正确
/// （修复前用 out string 封送，会泄漏 COM 分配的内存；改为 IntPtr 后需确认路径仍能正确读出）。
/// </summary>
internal static class PathProbe
{
    private const uint SIGDN_FILESYSPATH = 0x80058000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out Fixed.IShellItem ppv);

    [STAThread]
    public static int Run()
    {
        int bad = 0;
        string tempFile = Path.Combine(Path.GetTempPath(), "jichuan-pathprobe.txt");
        File.WriteAllText(tempFile, "probe");
        string tempDir = Path.GetTempPath().TrimEnd('\\');

        foreach (var target in new[] { tempFile, tempDir })
        {
            Fixed.IShellItem? item = null;
            try
            {
                var iid = typeof(Fixed.IShellItem).GUID;
                int hr = SHCreateItemFromParsingName(target, IntPtr.Zero, ref iid, out item);
                if (hr != 0 || item == null)
                {
                    Console.WriteLine($"  ✗ 创建 IShellItem 失败 hr=0x{hr:X8}  {target}");
                    bad++;
                    continue;
                }

                // 与 PickPathDialog.GetPath 完全相同的读法
                if (item.GetDisplayName(SIGDN_FILESYSPATH, out IntPtr ptr) != 0 || ptr == IntPtr.Zero)
                {
                    Console.WriteLine($"  ✗ GetDisplayName 失败  {target}");
                    bad++;
                    continue;
                }
                string got;
                try { got = Marshal.PtrToStringUni(ptr) ?? ""; }
                finally { Marshal.FreeCoTaskMem(ptr); }

                bool same = string.Equals(Path.GetFullPath(got), Path.GetFullPath(target),
                    StringComparison.OrdinalIgnoreCase);
                Console.WriteLine($"  {(same ? "✓" : "✗")} 路径读取：{got}");
                if (!same) bad++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  ✗ 异常：{ex.GetType().Name} {ex.Message}");
                bad++;
            }
            finally
            {
                if (item != null) try { Marshal.ReleaseComObject(item); } catch { }
            }
        }

        try { File.Delete(tempFile); } catch { }
        return bad;
    }
}
