using System.Runtime.InteropServices;

namespace OnlyUnzip.Core;

/// <summary>程序数据目录。默认放在程序目录的 data 下，与旧版的便携方式一致；不可写时改用用户目录。</summary>
public sealed class AppPaths
{
    public AppPaths(string dataDir, string appDir)
    {
        DataDir = dataDir;
        AppDir = appDir;
        Directory.CreateDirectory(DataDir);
    }

    public string AppDir { get; }
    public string DataDir { get; }
    public string SettingsFile => Path.Combine(DataDir, "settings.json");
    public string PasswordFile => Path.Combine(DataDir, "passwords.json");
    public string HistoryDir => Path.Combine(DataDir, "history");
    public string BackupDir => Path.Combine(DataDir, "backup");
    public string LogFile => Path.Combine(DataDir, "error.log");
    public string DefaultSevenZip => Path.Combine(AppDir, "7-Zip", OperatingSystem.IsWindows() ? "7z.exe" : "7zz");

    public static AppPaths CreateDefault()
    {
        var appDir = AppContext.BaseDirectory;
        var portable = Path.Combine(appDir, "data");
        if (IsWritable(appDir)) return new AppPaths(portable, appDir);
        var localRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var local = Path.Combine(localRoot, Constants.AppName);
        // 改名前的数据目录：首次使用新名称时整体搬过来
        var old = Path.Combine(localRoot, "OnlyUnzip");
        if (!Directory.Exists(local) && Directory.Exists(old))
        {
            try { Directory.Move(old, local); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return new AppPaths(local, appDir);
    }

    private static bool IsWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>文件与文件夹操作的通用方法。</summary>
public static class FileOps
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool PathEquals(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), PathComparison);

    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>判断 child 是否位于 parent 之内或与其相同。</summary>
    public static bool IsSubPath(string parent, string child)
    {
        var p = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var c = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return c.StartsWith(p, PathComparison);
    }

    /// <summary>
    /// 规范化要新建的文件夹名称。Windows 会去掉名称两端的空格和末尾的点，
    /// 旧版因此多次出现找不到目标文件夹的问题，这里在创建前就处理掉。
    /// </summary>
    public static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var cleaned = new string(chars).Trim().TrimEnd('.', ' ').Trim();
        return string.IsNullOrEmpty(cleaned) ? "解压结果" : cleaned;
    }

    /// <summary>按 Windows 的方式生成不重名的名称：name (1).ext、name (2).ext。</summary>
    public static string UniqueName(string directory, string name, bool isDirectory)
    {
        if (!Exists(Path.Combine(directory, name))) return name;
        string title = name, ext = string.Empty;
        if (!isDirectory)
        {
            ext = Path.GetExtension(name);
            title = name[..^ext.Length];
        }
        for (var i = 1; ; i++)
        {
            var candidate = $"{title} ({i}){ext}";
            if (!Exists(Path.Combine(directory, candidate))) return candidate;
        }
    }

    /// <summary>移动文件或文件夹到目标文件夹内，重名时自动编号，返回新路径。</summary>
    public static string MoveInto(string source, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        var isDir = Directory.Exists(source);
        var name = UniqueName(targetDir, Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar)), isDir);
        var dest = Path.Combine(targetDir, name);
        MovePath(source, dest);
        return dest;
    }

    public static void MovePath(string source, string dest)
    {
        if (Directory.Exists(source))
        {
            try
            {
                Directory.Move(source, dest);
            }
            catch (IOException) when (!SameRoot(source, dest))
            {
                // 跨盘移动文件夹时 Directory.Move 不可用，改为复制后删除
                CopyDirectory(source, dest);
                Directory.Delete(source, true);
            }
        }
        else
        {
            File.Move(source, dest);
        }
    }

    private static bool SameRoot(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), PathComparison);

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)));
    }

    public static void DeletePath(string path)
    {
        if (Directory.Exists(path))
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, true);
        }
        else if (File.Exists(path))
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
    }

    /// <summary>删除到回收站；非 Windows 平台直接删除。</summary>
    /// <summary>
    /// 这个位置能否移到回收站。网络位置和 U 盘这类可移动磁盘没有回收站，
    /// 系统会直接永久删除，所以调用方应保留文件。
    /// </summary>
    public static bool HasRecycleBin(string path)
    {
        if (!OperatingSystem.IsWindows()) return true;
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        try
        {
            var root = Path.GetPathRoot(full);
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void DeleteToRecycleBin(string path) => DeleteToRecycleBin(new[] { path });

    /// <summary>一次调用把多个文件移到回收站（例如一组分卷），比逐个调用快得多。</summary>
    public static void DeleteToRecycleBin(IEnumerable<string> paths)
    {
        var list = paths.Where(Exists).Select(Path.GetFullPath).ToList();
        if (list.Count == 0) return;
        if (!OperatingSystem.IsWindows())
        {
            foreach (var p in list) DeletePath(p);
            return;
        }
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            // 多个路径用 \0 分隔，最后以两个 \0 结束
            pFrom = string.Concat(list.Select(p => p + "\0")) + "\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT,
        };
        var code = SHFileOperation(ref op);
        if (code != 0 && list.FirstOrDefault(Exists) is { } left)
            throw new IOException($"无法将文件移到回收站：{left}，错误码 {code}");
    }

    /// <summary>删除文件夹内所有空的子文件夹，自底向上。</summary>
    public static void DeleteEmptySubfolders(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var sub in Directory.GetDirectories(dir))
        {
            DeleteEmptySubfolders(sub);
            if (!Directory.EnumerateFileSystemEntries(sub).Any()) Directory.Delete(sub);
        }
    }

    public static long GetSize(string path)
    {
        if (File.Exists(path)) return new FileInfo(path).Length;
        if (!Directory.Exists(path)) return 0;
        return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
    }

    /// <summary>重命名文件，目标已存在时自动编号，返回新路径。</summary>
    public static string RenameFile(string path, string newName)
    {
        var dir = Path.GetDirectoryName(path)!;
        if (string.Equals(Path.GetFileName(path), newName, StringComparison.Ordinal)) return path;
        var finalName = string.Equals(Path.GetFileName(path), newName, PathComparison)
            ? newName
            : UniqueName(dir, newName, false);
        var dest = Path.Combine(dir, finalName);
        File.Move(path, dest);
        return dest;
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);
}
