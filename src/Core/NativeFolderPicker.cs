using System.IO;
using System.Runtime.InteropServices;

namespace SteamworkUploader.Services;

/// <summary>
/// Opens the modern Windows Explorer folder picker (IFileOpenDialog with FOS_PICKFOLDERS)
/// instead of the legacy WinForms tree-view FolderBrowserDialog on .NET Framework 4.8.
/// </summary>
internal static class NativeFolderPicker
{
    public static string? Show(IntPtr ownerHandle, string title, string? initialDirectory)
    {
        IFileOpenDialog? dialog = null;
        IShellItem? initialItem = null;
        IShellItem? resultItem = null;
        try
        {
            dialog = (IFileOpenDialog)new FileOpenDialogComObject();
            dialog.GetOptions(out uint options);
            options |= FosPickFolders | FosForceFileSystem | FosPathMustExist | FosNoTestFileCreate;
            dialog.SetOptions(options);
            if (!string.IsNullOrWhiteSpace(title))
                dialog.SetTitle(title);

            if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            {
                Guid shellItemGuid = typeof(IShellItem).GUID;
                if (SHCreateItemFromParsingName(initialDirectory!, IntPtr.Zero, ref shellItemGuid, out initialItem) == 0 && initialItem is not null)
                    dialog.SetFolder(initialItem);
            }

            int hr = dialog.Show(ownerHandle);
            if (hr != 0)
                return null; // User cancelled (ERROR_CANCELLED = 0x800704C7) or closed dialog.

            dialog.GetResult(out resultItem);
            if (resultItem is null)
                return null;

            resultItem.GetDisplayName(SigdnFileSysPath, out string path);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        finally
        {
            if (resultItem is not null) Marshal.ReleaseComObject(resultItem);
            if (initialItem is not null) Marshal.ReleaseComObject(initialItem);
            if (dialog is not null) Marshal.ReleaseComObject(dialog);
        }
    }

    private const uint FosPickFolders = 0x00000020;
    private const uint FosForceFileSystem = 0x00000040;
    private const uint FosPathMustExist = 0x00000800;
    private const uint FosNoTestFileCreate = 0x00010000;
    private const uint SigdnFileSysPath = 0x80058000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [ComImport]
    [Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
    private class FileOpenDialogComObject
    {
    }

    [ComImport]
    [Guid("42f85136-db7e-439c-85f1-e4075d135fc8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr hwndOwner);
        void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(uint fos);
        void GetOptions(out uint pfos);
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
        void GetResults(out IntPtr ppenum);
        void GetSelectedItems(out IntPtr ppsai);
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }
}
