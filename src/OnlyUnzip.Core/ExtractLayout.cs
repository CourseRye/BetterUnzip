namespace OnlyUnzip.Core;

/// <summary>把临时文件夹中的解压结果整理后放到目标位置。</summary>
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

    /// <summary>
    /// 结果总是放进与压缩包同名的文件夹（已存在时自动编号），返回这个文件夹。
    /// 整理：去掉一层套一层的空壳文件夹，例如 资料/外层/中间/{x,y} 变成 资料/{x,y}。
    /// 平铺：所有文件放到同一层，子文件夹删除，重名的自动编号。
    /// </summary>
    /// <param name="track">临时文件夹里需要跟踪的文件；不为空时，把它们移动后的新路径写进 moved</param>
    public static string Place(string tempDir, string targetDir, string title, ExtractLayoutMode mode,
        IReadOnlyCollection<string>? track = null, List<string>? moved = null)
    {
        Directory.CreateDirectory(targetDir);
        var dest = CreateUniqueFolder(targetDir, FileOps.SanitizeFolderName(title));
        var tracked = track is { Count: > 0 } && moved is not null
            ? new HashSet<string>(track.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase)
            : null;
        if (mode == ExtractLayoutMode.Flatten)
        {
            foreach (var file in Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories)
                         .OrderBy(f => f, NaturalComparer.Instance))
            {
                var to = FileOps.MoveInto(file, dest);
                if (tracked?.Contains(Path.GetFullPath(file)) == true) moved!.Add(to);
            }
            return dest;
        }

        var content = FirstMultiItemPath(tempDir);
        // 每一项移到了哪里，用来推算被跟踪的文件的新位置
        var map = new List<(string From, string To)>();
        if (File.Exists(content))
            map.Add((content, FileOps.MoveInto(content, dest)));
        else
            map.AddRange(MoveChildren(content, dest));
        if (tracked is not null)
        {
            foreach (var path in tracked)
            {
                foreach (var (from, to) in map)
                {
                    var full = Path.GetFullPath(from);
                    if (string.Equals(path, full, StringComparison.OrdinalIgnoreCase))
                        moved!.Add(to);
                    else if (path.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        moved!.Add(Path.Combine(to, path[(full.Length + 1)..]));
                    else continue;
                    break;
                }
            }
        }
        return dest;
    }

    private static string CreateUniqueFolder(string parent, string name)
    {
        var dest = Path.Combine(parent, FileOps.UniqueName(parent, name, true));
        Directory.CreateDirectory(dest);
        return dest;
    }

    private static List<(string From, string To)> MoveChildren(string from, string to)
    {
        Directory.CreateDirectory(to);
        var result = new List<(string, string)>();
        foreach (var child in Directory.GetFileSystemEntries(from).OrderBy(c => c, NaturalComparer.Instance))
            result.Add((child, FileOps.MoveInto(child, to)));
        return result;
    }
}
