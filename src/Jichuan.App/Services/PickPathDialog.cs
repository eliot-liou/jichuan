using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Jichuan.App.Services;

/// <summary>
/// 原生 IFileOpenDialog 封装——与 Electron dialog.showOpenDialog 调用的是同一个 Windows 底层 COM API。
/// Windows 机制限制：文件/文件夹两种模式互斥（Electron 把 openFile+openDirectory 组合传入时
/// openDirectory 优先，实际弹出的也是文件夹选择器），故拆成 Files / Folders 两种模式由调用方选择。
/// </summary>
public static class PickPathDialog
{
    public enum Mode { Files, Folders }

    /// <summary>最近一次 <see cref="Show"/> 的失败原因；用户主动取消时为 null。</summary>
    public static string? LastError { get; private set; }

    /// <summary>弹出原生对话框。取消/失败返回 null（失败原因见 <see cref="LastError"/>）。</summary>
    public static List<string>? Show(IntPtr owner, string title, Mode mode, bool multiSelect, string? startDir = null)
    {
        LastError = null;
        IFileOpenDialog? dlg = null;
        try
        {
            dlg = (IFileOpenDialog)new FileOpenDialogRCW();

            dlg.GetOptions(out uint fos);
            fos |= FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOREADONLYRETURN | FOS_DONTADDTORECENT;
            if (mode == Mode.Folders) fos |= FOS_PICKFOLDERS;          // openDirectory
            if (multiSelect) fos |= FOS_ALLOWMULTISELECT;              // multiSelections
            dlg.SetOptions(fos);
            dlg.SetTitle(title);
            dlg.SetOkButtonLabel(mode == Mode.Folders ? "选择文件夹" : "打开");

            if (mode == Mode.Files)
            {
                // 注意：SetFileTypes 的数组参数必须显式按 C 数组（LPArray）封送。
                // 用默认封送（SAFEARRAY）会走 typelib 封送器，直接抛
                // COMException 0x80131165「Type library is not registered」，
                // 导致「选择文件」对话框完全弹不出来（文件夹模式不调用此方法，故不受影响）。
                int hr = dlg.SetFileTypes(1, new[]
                {
                    new COMDLG_FILTERSPEC { pszName = "所有文件", pszSpec = "*.*" }
                });
                if (hr != 0) throw new COMException($"SetFileTypes 失败 (hr=0x{hr:X8})", hr);
                dlg.SetFileTypeIndex(1);
            }

            if (!string.IsNullOrEmpty(startDir))
            {
                try
                {
                    var iidItem = typeof(IShellItem).GUID;
                    if (SHCreateItemFromParsingName(startDir, IntPtr.Zero, ref iidItem, out var item) == 0)
                        dlg.SetDefaultFolder(item);
                }
                catch { /* 目录不存在则用系统记忆 */ }
            }

            int shown = dlg.Show(owner);
            if (shown != 0)
            {
                // 用户取消 = 0x800704C7（ERROR_CANCELLED），不算错误
                if (shown != unchecked((int)0x800704C7))
                    LastError = $"对话框打开失败 (hr=0x{shown:X8})";
                return null;
            }

            // 多选：GetResults 返回全部选中项（文件或文件夹均适用）
            if (multiSelect && dlg.GetResults(out var array) == 0 && array != null)
            {
                var list = new List<string>();
                array.GetCount(out uint n);
                for (uint i = 0; i < n; i++)
                {
                    if (array.GetItemAt(i, out var item) == 0)
                    {
                        var p = GetPath(item);
                        if (!string.IsNullOrEmpty(p)) list.Add(p);
                    }
                }
                if (list.Count == 0) { LastError = "没有读到所选文件路径"; return null; }
                return list;
            }

            // 单选：GetResult 直接返回
            if (dlg.GetResult(out var single) == 0)
            {
                var p = GetPath(single);
                if (!string.IsNullOrEmpty(p)) return new List<string> { p };
            }

            LastError = "没有读到所选路径";
            return null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
        finally
        {
            if (dlg != null)
                try { Marshal.ReleaseComObject(dlg); } catch { }
        }
    }

    /// <summary>取 IShellItem 的文件系统路径（并释放 COM 分配的字符串，避免泄漏）。</summary>
    private static string? GetPath(IShellItem item)
    {
        if (item.GetDisplayName(SIGDN_FILESYSPATH, out IntPtr ptr) != 0 || ptr == IntPtr.Zero)
            return null;
        try { return Marshal.PtrToStringUni(ptr); }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }

    // ── COM 常量 ──
    private const uint FOS_FORCEFILESYSTEM = 0x40;
    private const uint FOS_PATHMUSTEXIST = 0x800;
    private const uint FOS_PICKFOLDERS = 0x20;
    private const uint FOS_ALLOWMULTISELECT = 0x200;
    private const uint FOS_NOREADONLYRETURN = 0x8000;
    private const uint FOS_DONTADDTORECENT = 0x2000000;
    private const uint SIGDN_FILESYSPATH = 0x80058000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialogRCW { }

    /// <summary>IFileOpenDialog（含 IFileDialog），vtable 顺序严格按 Windows SDK shobjidl.idl。</summary>
    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        // IModalWindow
        [PreserveSig] int Show(IntPtr hwndOwner);
        // IFileDialog —— 注意 SetFileTypes 的数组必须显式 LPArray（默认 SAFEARRAY 会抛 0x80131165）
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
        // IFileOpenDialog
        [PreserveSig] int GetResults(out IShellItemArray ppfod);
        [PreserveSig] int GetSelectedItems(out IShellItemArray ppsai);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        // IUnknown 由运行时提供，以下从 BindToHandler 开始
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        // 返回的字符串由 COM 用 CoTaskMem 分配，调用方负责释放（见 GetPath）
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-1681EF38758F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyDescriptionList(IntPtr key, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemAt(uint dwIndex, out IShellItem ppsi);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);
}
