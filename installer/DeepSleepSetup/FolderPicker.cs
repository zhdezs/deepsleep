using System;
using System.Runtime.InteropServices;

namespace DeepSleepSetup;

/// <summary>
/// 选文件夹的对话框。
///
/// 为什么不用 System.Windows.Forms.FolderBrowserDialog：那是 Win95 时代的树形老框，跟这套界面完全不搭；
/// 也不用 net8 的 OpenFolderDialog（net48 没有）。这里直接调 Vista 起的 IFileDialog(FOS_PICKFOLDERS)，
/// 出来就是系统原生的现代文件夹选择框。
/// </summary>
internal static class FolderPicker
{
    private const uint FOS_PICKFOLDERS = 0x00000020;
    private const uint FOS_FORCEFILESYSTEM = 0x00000040;
    private const uint FOS_PATHMUSTEXIST = 0x00000800;
    private const uint SIGDN_FILESYSPATH = 0x80058000;

    private static readonly Guid CLSID_FileOpenDialog = new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
    private static readonly Guid IID_IShellItem = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    /// <summary>打开选择框；用户取消或 COM 不可用时返回 null（调用方保留原路径即可）。</summary>
    public static string? Pick(IntPtr owner, string? initialDir, string title)
    {
        IFileDialog? dlg = null;
        try
        {
            var type = Type.GetTypeFromCLSID(CLSID_FileOpenDialog);
            if (type == null) return null;
            dlg = Activator.CreateInstance(type) as IFileDialog;
            if (dlg == null) return null;

            dlg.GetOptions(out uint opts);
            dlg.SetOptions(opts | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST);
            try { dlg.SetTitle(title); } catch { }
            try { dlg.SetOkButtonLabel("选择此文件夹"); } catch { }

            if (!string.IsNullOrWhiteSpace(initialDir))
            {
                try
                {
                    Guid iid = IID_IShellItem;     // ref 不能传静态只读字段，先落成局部变量
                    if (SHCreateItemFromParsingName(initialDir, IntPtr.Zero, ref iid, out IShellItem? folder) == 0
                        && folder != null)
                    {
                        try { dlg.SetFolder(folder); } catch { }
                        Marshal.ReleaseComObject(folder);
                    }
                }
                catch { }
            }

            if (dlg.Show(owner) != 0) return null;      // 用户点了取消

            dlg.GetResult(out IShellItem? item);
            if (item == null) return null;
            try
            {
                item.GetDisplayName(SIGDN_FILESYSPATH, out IntPtr psz);
                if (psz == IntPtr.Zero) return null;
                try { return Marshal.PtrToStringUni(psz); }
                finally { Marshal.FreeCoTaskMem(psz); }
            }
            finally { Marshal.ReleaseComObject(item); }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (dlg != null) { try { Marshal.ReleaseComObject(dlg); } catch { } }
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath, IntPtr pbc,
        ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    /// <summary>
    /// COM 接口必须把所有方法按 vtable 顺序声明全，少一个后面的调用就全错位。
    /// 用不到的方法用 IntPtr 占位，别删。
    /// </summary>
    [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr parent);
        void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(uint fos);
        void GetOptions(out uint fos);
        void SetDefaultFolder(IShellItem psi);
        void SetFolder(IShellItem psi);
        void GetFolder(out IShellItem ppsi);
        void GetCurrentSelection(out IShellItem ppsi);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void GetResult(out IShellItem ppsi);
        void AddPlace(IShellItem psi, int fdap);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr pFilter);
    }
}
