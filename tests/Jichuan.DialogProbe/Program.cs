using System.Runtime.InteropServices;

namespace Jichuan.DialogProbe;

// ── 当前线上写法（修复前）：SetFileTypes 用默认数组封送、GetDisplayName 用 out string ──
internal static class Current
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    public class FileOpenDialogRCW { }

    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr hwndOwner);
        [PreserveSig] int SetFileTypes(uint cFileTypes, COMDLG_FILTERSPEC[] rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise(IntPtr pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOptions(uint fos);
        [PreserveSig] int GetOptions(out uint pfos);
        [PreserveSig] int SetDefaultFolder(IShellItem psi);
        [PreserveSig] int SetFolder(IShellItem psi);
        [PreserveSig] int GetFolder(out IShellItem ppsi);
        [PreserveSig] int GetCurrentSelection(out IShellItem ppsi);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetFileName(out IntPtr pszName);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszOkButtonLabel);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult(out IShellItem ppsi);
        [PreserveSig] int AddPlace(IShellItem psi, int fdap);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] int SetClientGuid(ref Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr pFilter);
        [PreserveSig] int GetResults(out IShellItemArray ppfod);
        [PreserveSig] int GetSelectedItems(out IShellItemArray ppsai);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-1681EF38758F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyDescriptionList(IntPtr key, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemAt(uint dwIndex, out IShellItem ppsi);
    }
}

// ── 修正写法（修复后）：SetFileTypes 显式 LPArray、GetDisplayName 返回 IntPtr 手动释放 ──
internal static class Fixed
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    public class FileOpenDialogRCW { }

    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr hwndOwner);
        [PreserveSig] int SetFileTypes(uint cFileTypes,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] COMDLG_FILTERSPEC[] rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise(IntPtr pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOptions(uint fos);
        [PreserveSig] int GetOptions(out uint pfos);
        [PreserveSig] int SetDefaultFolder(IShellItem psi);
        [PreserveSig] int SetFolder(IShellItem psi);
        [PreserveSig] int GetFolder(out IShellItem ppsi);
        [PreserveSig] int GetCurrentSelection(out IShellItem ppsi);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetFileName(out IntPtr pszName);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszOkButtonLabel);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult(out IShellItem ppsi);
        [PreserveSig] int AddPlace(IShellItem psi, int fdap);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] int SetClientGuid(ref Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr pFilter);
        [PreserveSig] int GetResults(out IShellItemArray ppfod);
        [PreserveSig] int GetSelectedItems(out IShellItemArray ppsai);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-1681EF38758F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyDescriptionList(IntPtr key, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemAt(uint dwIndex, out IShellItem ppsi);
    }
}

internal static class Program
{
    private const uint FOS_FORCEFILESYSTEM = 0x40;
    private const uint FOS_PATHMUSTEXIST = 0x800;
    private const uint FOS_NOREADONLYRETURN = 0x8000;
    private const uint FOS_DONTADDTORECENT = 0x2000000;
    private const uint FOS_ALLOWMULTISELECT = 0x200;

    [STAThread]
    private static int Main(string[] args)
    {
        var which = args.Length > 0 ? args[0] : "both";
        int bad = 0;

        if (which is "both" or "current")
        {
            Console.WriteLine("== 修复前写法（SetFileTypes 默认数组封送）==");
            bad += ProbeCurrent();
        }

        if (which is "both" or "fixed")
        {
            Console.WriteLine();
            Console.WriteLine("== 修复后写法（SetFileTypes 显式 LPArray）==");
            bad += ProbeFixed();
        }

        if (which is "both" or "path")
        {
            Console.WriteLine();
            Console.WriteLine("== 路径读取（IntPtr + FreeCoTaskMem）==");
            bad += PathProbe.Run();
        }

        if (which is "both" or "show")
        {
            Console.WriteLine();
            Console.WriteLine("== 端到端：真正弹出「选择文件」对话框（自动关闭）==");
            bad += ShowProbe.Run(filesMode: true);

            Console.WriteLine();
            Console.WriteLine("== 端到端：真正弹出「选择文件夹」对话框（自动关闭）==");
            bad += ShowProbe.Run(filesMode: false);
        }

        Console.WriteLine();
        Console.WriteLine(bad == 0 ? "结果：全部通过" : $"结果：{bad} 项失败");
        return bad;
    }

    private static int ProbeCurrent()
    {
        int bad = 0;
        Current.IFileOpenDialog? dlg = null;
        try
        {
            dlg = (Current.IFileOpenDialog)new Current.FileOpenDialogRCW();
            Console.WriteLine("  创建对象            OK");

            int hr = dlg.GetOptions(out uint fos);
            Console.WriteLine($"  GetOptions          hr=0x{hr:X8}");
            if (hr != 0) bad++;

            fos |= FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOREADONLYRETURN | FOS_DONTADDTORECENT
                   | FOS_ALLOWMULTISELECT;
            hr = dlg.SetOptions(fos);
            Console.WriteLine($"  SetOptions          hr=0x{hr:X8}");
            if (hr != 0) bad++;

            hr = dlg.SetTitle("探测");
            Console.WriteLine($"  SetTitle            hr=0x{hr:X8}");
            if (hr != 0) bad++;

            hr = dlg.SetOkButtonLabel("打开");
            Console.WriteLine($"  SetOkButtonLabel    hr=0x{hr:X8}");
            if (hr != 0) bad++;

            // 关键：只有「文件模式」才走到这里（文件夹模式不调用）
            hr = dlg.SetFileTypes(1, new[]
            {
                new Current.COMDLG_FILTERSPEC { pszName = "所有文件", pszSpec = "*.*" }
            });
            Console.WriteLine($"  SetFileTypes        hr=0x{hr:X8}  {(hr == 0 ? "OK" : "失败")}");
            if (hr != 0) bad++;

            hr = dlg.SetFileTypeIndex(1);
            Console.WriteLine($"  SetFileTypeIndex    hr=0x{hr:X8}");
            if (hr != 0) bad++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ✗ 异常：{ex.GetType().Name} {ex.Message}");
            Console.WriteLine("    ↑ 这就是「选择文件」对话框完全弹不出来的根因");
            bad++;
        }
        finally
        {
            if (dlg != null) try { Marshal.ReleaseComObject(dlg); } catch { }
        }
        return bad;
    }

    private static int ProbeFixed()
    {
        int bad = 0;
        Fixed.IFileOpenDialog? dlg = null;
        try
        {
            dlg = (Fixed.IFileOpenDialog)new Fixed.FileOpenDialogRCW();
            Console.WriteLine("  创建对象            OK");

            int hr = dlg.GetOptions(out uint fos);
            Console.WriteLine($"  GetOptions          hr=0x{hr:X8}");
            if (hr != 0) bad++;

            fos |= FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOREADONLYRETURN | FOS_DONTADDTORECENT
                   | FOS_ALLOWMULTISELECT;
            hr = dlg.SetOptions(fos);
            Console.WriteLine($"  SetOptions          hr=0x{hr:X8}");
            if (hr != 0) bad++;

            hr = dlg.SetTitle("探测");
            Console.WriteLine($"  SetTitle            hr=0x{hr:X8}");
            if (hr != 0) bad++;

            hr = dlg.SetOkButtonLabel("打开");
            Console.WriteLine($"  SetOkButtonLabel    hr=0x{hr:X8}");
            if (hr != 0) bad++;

            hr = dlg.SetFileTypes(1, new[]
            {
                new Fixed.COMDLG_FILTERSPEC { pszName = "所有文件", pszSpec = "*.*" }
            });
            Console.WriteLine($"  SetFileTypes        hr=0x{hr:X8}  {(hr == 0 ? "✓ OK" : "失败")}");
            if (hr != 0) bad++;

            hr = dlg.SetFileTypeIndex(1);
            Console.WriteLine($"  SetFileTypeIndex    hr=0x{hr:X8}");
            if (hr != 0) bad++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ✗ 异常：{ex.GetType().Name} {ex.Message}");
            bad++;
        }
        finally
        {
            if (dlg != null) try { Marshal.ReleaseComObject(dlg); } catch { }
        }
        return bad;
    }
}
