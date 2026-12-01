using System.Runtime.InteropServices;

namespace OnlyUnzip.App;

/// <summary>
/// 文件和文件夹选择框。直接使用 Windows 的原生对话框（IFileOpenDialog / IFileSaveDialog）：
/// WinRT 的 FileOpenPicker 在未打包的程序里不稳定，以管理员身份运行时会直接报错；
/// 原生对话框没有这些限制，还支持一次选多个文件夹。
/// </summary>
public static class Pickers
{
    private const uint FOS_OVERWRITEPROMPT = 0x2;
    private const uint FOS_NOCHANGEDIR = 0x8;
    private const uint FOS_PICKFOLDERS = 0x20;
    private const uint FOS_FORCEFILESYSTEM = 0x40;
    private const uint FOS_ALLOWMULTISELECT = 0x200;
    private const uint FOS_PATHMUSTEXIST = 0x800;
    private const uint FOS_FILEMUSTEXIST = 0x1000;
    private const uint SIGDN_FILESYSPATH = 0x80058000;
    private const int ERROR_CANCELLED = unchecked((int)0x800704C7);

    private static nint Owner => Services.MainWindow?.Handle ?? 0;

    /// <summary>选一个或多个文件夹，取消时返回空列表。</summary>
    public static Task<IReadOnlyList<string>> PickFoldersAsync(string title)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialogClass();
        try
        {
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | FOS_PICKFOLDERS | FOS_ALLOWMULTISELECT | FOS_FORCEFILESYSTEM |
                              FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR);
            dialog.SetTitle(title);
            if (!ShowDialog(dialog.Show(Owner))) return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            dialog.GetResults(out var items);
            return Task.FromResult<IReadOnlyList<string>>(Paths(items));
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    /// <summary>选一个或多个文件。types 形如 ".txt"，为空时不限类型。</summary>
    public static Task<IReadOnlyList<string>> PickFilesAsync(string title, params string[] types)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialogClass();
        try
        {
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | FOS_ALLOWMULTISELECT | FOS_FORCEFILESYSTEM | FOS_FILEMUSTEXIST | FOS_NOCHANGEDIR);
            dialog.SetTitle(title);
            if (types.Length > 0)
            {
                var spec = string.Join(";", types.Select(t => "*" + t));
                var filters = new[]
                {
                    new FilterSpec { Name = "支持的文件", Spec = spec },
                    new FilterSpec { Name = "所有文件", Spec = "*.*" },
                };
                dialog.SetFileTypes((uint)filters.Length, filters);
            }
            if (!ShowDialog(dialog.Show(Owner))) return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            dialog.GetResults(out var items);
            return Task.FromResult<IReadOnlyList<string>>(Paths(items));
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    /// <summary>选择保存位置，取消时返回 null。</summary>
    public static Task<string?> PickSaveTextAsync(string title, string suggestedName)
    {
        var dialog = (IFileDialog)new FileSaveDialogClass();
        try
        {
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | FOS_OVERWRITEPROMPT | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR);
            dialog.SetTitle(title);
            dialog.SetFileTypes(1, new[] { new FilterSpec { Name = "文本文件", Spec = "*.txt" } });
            dialog.SetDefaultExtension("txt");
            dialog.SetFileName(suggestedName);
            if (!ShowDialog(dialog.Show(Owner))) return Task.FromResult<string?>(null);
            dialog.GetResult(out var item);
            return Task.FromResult<string?>(PathOf(item));
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    /// <summary>用户取消返回 false，其他错误照常抛出。</summary>
    private static bool ShowDialog(int hr)
    {
        if (hr == ERROR_CANCELLED) return false;
        Marshal.ThrowExceptionForHR(hr);
        return true;
    }

    private static List<string> Paths(IShellItemArray items)
    {
        var list = new List<string>();
        items.GetCount(out var count);
        for (uint i = 0; i < count; i++)
        {
            items.GetItemAt(i, out var item);
            list.Add(PathOf(item));
        }
        return list;
    }

    private static string PathOf(IShellItem item)
    {
        item.GetDisplayName(SIGDN_FILESYSPATH, out var ptr);
        try
        {
            return Marshal.PtrToStringUni(ptr) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    // ---------- COM 声明 ----------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FilterSpec
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Spec;
    }

    [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
    private class FileOpenDialogClass { }

    [ComImport, Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B")]
    private class FileSaveDialogClass { }

    [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(nint parent);
        void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray)] FilterSpec[] filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(nint events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
        void GetFolder(out IShellItem item);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
        void AddPlace(IShellItem item, int place);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(nint filter);
    }

    [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        // IFileDialog 的方法必须按原顺序重新声明
        [PreserveSig] int Show(nint parent);
        void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray)] FilterSpec[] filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(nint events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
        void GetFolder(out IShellItem item);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
        void AddPlace(IShellItem item, int place);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(nint filter);
        // IFileOpenDialog 自己的方法
        void GetResults(out IShellItemArray items);
        void GetSelectedItems(out IShellItemArray items);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint bindContext, ref Guid handler, ref Guid iid, out nint result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint sigdn, out nint name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(nint bindContext, ref Guid handler, ref Guid iid, out nint result);
        void GetPropertyStore(int flags, ref Guid iid, out nint store);
        void GetPropertyDescriptionList(nint key, ref Guid iid, out nint list);
        void GetAttributes(int attribFlags, uint mask, out uint attributes);
        void GetCount(out uint count);
        void GetItemAt(uint index, out IShellItem item);
        void EnumItems(out nint items);
    }
}
