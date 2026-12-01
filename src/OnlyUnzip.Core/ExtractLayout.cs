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
    public static string Place(string tempDir, string targetDir, string title, ExtractLayoutMode mode)
    {
        Directory.CreateDirectory(targetDir);
        var dest = CreateUniqueFolder(targetDir, FileOps.SanitizeFolderName(title));
        if (mode == ExtractLayoutMode.Flatten)
        {
            foreach (var file in Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories)
                         .OrderBy(f => f, NaturalComparer.Instance))
                FileOps.MoveInto(file, dest);
            return dest;
        }

        var content = FirstMultiItemPath(tempDir);
        if (File.Exists(content))
            FileOps.MoveInto(content, dest);
        else
            MoveChildren(content, dest);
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
