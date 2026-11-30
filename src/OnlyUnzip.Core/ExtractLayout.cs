namespace OnlyUnzip.Core;

/// <summary>把临时文件夹中的解压结果按解压模式移到目标位置，以及解散文件夹。</summary>
public static class ExtractLayout
{
    /// <summary>
    /// 从 dir 开始逐层往下找：某层只有一个文件夹就继续进入，直到遇到含多个项目的文件夹或单个文件。
    /// </summary>
    public static string FirstMultiItemPath(string dir)
    {
        var current = dir;
        while (true)
        {
            var children = Directory.GetFileSystemEntries(current);
            if (children.Length != 1) return current;
            if (File.Exists(children[0])) return children[0];
            current = children[0];
        }
    }

    /// <summary>按解压模式移动，返回主结果路径和全部移出的路径。</summary>
    public static (string MainPath, List<string> AllPaths) Place(string tempDir, string targetDir, string title,
        ExtractMode mode)
    {
        Directory.CreateDirectory(targetDir);
        var folderName = FileOps.SanitizeFolderName(title);
        switch (mode)
        {
            case ExtractMode.Smart:
            {
                var deepest = FirstMultiItemPath(tempDir);
                if (FileOps.PathEquals(deepest, tempDir))
                {
                    var dest = CreateUniqueFolder(targetDir, folderName);
                    MoveChildren(tempDir, dest);
                    return (dest, new List<string> { dest });
                }
                var moved = FileOps.MoveInto(deepest, targetDir);
                return (moved, new List<string> { moved });
            }
            case ExtractMode.SameFolder:
            {
                var dest = CreateUniqueFolder(targetDir, folderName);
                var children = Directory.GetFileSystemEntries(tempDir);
                // 包里只有一个与压缩文件同名的文件夹时，去掉这一层，避免出现“名称/名称”的双层嵌套
                if (children.Length == 1 && Directory.Exists(children[0]) &&
                    string.Equals(Path.GetFileName(children[0]), folderName, StringComparison.OrdinalIgnoreCase))
                    MoveChildren(children[0], dest);
                else
                    MoveChildren(tempDir, dest);
                return (dest, new List<string> { dest });
            }
            default:
            {
                var all = new List<string>();
                foreach (var child in Directory.GetFileSystemEntries(tempDir).OrderBy(c => c, NaturalComparer.Instance))
                    all.Add(FileOps.MoveInto(child, targetDir));
                var main = all.Count == 1 ? all[0] : targetDir;
                return (main, all);
            }
        }
    }

    /// <summary>解散文件夹。返回处理后的结果路径。</summary>
    public static string BreakFolder(string path, BreakFolderMode mode)
    {
        if (!Directory.Exists(path)) return path;
        switch (mode)
        {
            case BreakFolderMode.MoveBottom:
            {
                var deepest = FirstMultiItemPath(path);
                if (FileOps.PathEquals(deepest, path)) return path;
                var parent = Path.GetDirectoryName(path)!;
                var staged = StageOut(deepest, parent);
                FileOps.DeletePath(path); // 只剩空的中间层
                var dest = FileOps.MoveInto(staged, parent);
                Directory.Delete(Path.GetDirectoryName(staged)!, true);
                return dest;
            }
            case BreakFolderMode.MoveToTop:
            {
                var deepest = FirstMultiItemPath(path);
                if (FileOps.PathEquals(deepest, path)) return path;
                var staged = StageOut(deepest, path);
                // 删除已空的中间层，再把内容放回顶层
                foreach (var child in Directory.GetFileSystemEntries(path))
                    if (!FileOps.PathEquals(child, Path.GetDirectoryName(staged)!)) FileOps.DeletePath(child);
                if (Directory.Exists(staged))
                {
                    MoveChildren(staged, path);
                    Directory.Delete(Path.GetDirectoryName(staged)!, true);
                }
                else
                {
                    FileOps.MoveInto(staged, path);
                    Directory.Delete(Path.GetDirectoryName(staged)!, true);
                }
                return path;
            }
            default:
            {
                foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories)
                             .Where(f => !FileOps.PathEquals(Path.GetDirectoryName(f)!, path))
                             .OrderBy(f => f, NaturalComparer.Instance))
                    FileOps.MoveInto(file, path);
                FileOps.DeleteEmptySubfolders(path);
                return path;
            }
        }
    }

    /// <summary>把 item 先移到 container 下的一个唯一暂存文件夹里，避免与中间层同名冲突。</summary>
    private static string StageOut(string item, string container)
    {
        var stage = Path.Combine(container, Constants.TempFolderPrefix + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stage);
        var dest = Path.Combine(stage, Path.GetFileName(item));
        FileOps.MovePath(item, dest);
        return dest;
    }

    private static string CreateUniqueFolder(string parent, string name)
    {
        var dest = Path.Combine(parent, FileOps.UniqueName(parent, name, true));
        Directory.CreateDirectory(dest);
        return dest;
    }

    private static void MoveChildren(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var child in Directory.GetFileSystemEntries(from).OrderBy(c => c, NaturalComparer.Instance))
            FileOps.MoveInto(child, to);
    }
}
