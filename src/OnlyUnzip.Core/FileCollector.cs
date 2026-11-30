using System.Text.RegularExpressions;

namespace OnlyUnzip.Core;

/// <summary>从拖入的路径中收集文件、预筛选、识别压缩文件并按分卷分组。</summary>
public static class FileCollector
{
    /// <summary>展开路径：文件夹递归取出全部文件，忽略本程序的临时解压文件夹。</summary>
    public static List<string> ExpandPaths(IEnumerable<string> paths)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var path = Path.GetFullPath(raw.Trim().Trim('"'));
            if (File.Exists(path))
            {
                if (seen.Add(path)) result.Add(path);
            }
            else if (Directory.Exists(path))
            {
                foreach (var file in EnumerateFilesSafe(path))
                    if (seen.Add(file)) result.Add(file);
            }
        }
        return result;
    }

    private static IEnumerable<string> EnumerateFilesSafe(string dir)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(current);
                dirs = Directory.GetDirectories(current);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var f in files.OrderBy(f => f, NaturalComparer.Instance)) yield return f;
            foreach (var d in dirs.OrderByDescending(d => d, NaturalComparer.Instance))
            {
                if (Path.GetFileName(d).StartsWith(Constants.TempFolderPrefix, StringComparison.Ordinal)) continue;
                stack.Push(d);
            }
        }
    }

    /// <summary>按黑白名单预筛选，规则为不区分大小写的正则表达式，作用于文件名。</summary>
    public static List<string> PreFilter(IEnumerable<string> files, AppSettings s)
    {
        if (s.PreFilterMode == PreFilterMode.Default) return files.ToList();
        var rules = (s.PreFilterMode == PreFilterMode.BlackList ? s.BlackList : s.WhiteList)
            .Select(TryRegex).Where(r => r is not null).Cast<Regex>().ToList();
        bool Hit(string f) => rules.Any(r => r.IsMatch(Path.GetFileName(f)));
        return s.PreFilterMode == PreFilterMode.BlackList
            ? files.Where(f => !Hit(f)).ToList()
            : files.Where(Hit).ToList();
    }

    private static Regex? TryRegex(string pattern)
    {
        try { return new Regex(pattern, RegexOptions.IgnoreCase); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>判断文件是否需要作为压缩文件处理。</summary>
    public static bool IsArchive(string file, AppSettings s)
    {
        if (s.TryUnknownFiletype) return true;
        var name = Path.GetFileName(file);
        if (ArchiveNaming.IsExcluded(name)) return false;
        if (ArchiveNaming.IsArchiveByName(name)) return true;
        return ArchiveSignature.Detect(file) != ArchiveSignature.Format.None;
    }

    /// <summary>把分卷归组，每组只保留首个分卷作为处理对象，并从所在目录补齐缺少的分卷。</summary>
    public static List<ArchiveItem> Group(IEnumerable<string> archives)
    {
        var items = new List<ArchiveItem>();
        var normal = new List<string>();
        var firstToMembers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in archives)
        {
            var name = Path.GetFileName(file);
            var first = ArchiveNaming.GuessFirstVolume(name);
            if (first is null)
            {
                normal.Add(file);
                continue;
            }
            var dir = Path.GetDirectoryName(file)!;
            var firstPath = Path.Combine(dir, first);
            if (!firstToMembers.TryGetValue(firstPath, out var members))
            {
                members = new List<string>();
                firstToMembers[firstPath] = members;
                order.Add(firstPath);
            }
            if (!members.Contains(file, StringComparer.OrdinalIgnoreCase)) members.Add(file);
            dirs.Add(dir);
        }

        // 补齐同目录下属于同一组、但没有被拖入的分卷
        foreach (var dir in dirs)
        {
            string[] siblings;
            try { siblings = Directory.GetFiles(dir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var path in siblings.OrderBy(p => p, NaturalComparer.Instance))
            {
                var first = ArchiveNaming.GuessFirstVolume(Path.GetFileName(path));
                if (first is null) continue;
                var firstPath = Path.Combine(dir, first);
                if (firstToMembers.TryGetValue(firstPath, out var members) &&
                    !members.Contains(path, StringComparer.OrdinalIgnoreCase))
                    members.Add(path);
            }
        }

        foreach (var file in normal) items.Add(new ArchiveItem(file, ArchiveRole.Normal, new[] { file }));
        foreach (var firstPath in order)
        {
            var members = firstToMembers[firstPath].OrderBy(p => p, NaturalComparer.Instance).ToList();
            // 首个分卷要排在最前，便于删除、移动时保持顺序
            var firstIndex = members.FindIndex(m => FileOps.PathEquals(m, firstPath));
            if (firstIndex > 0)
            {
                var f = members[firstIndex];
                members.RemoveAt(firstIndex);
                members.Insert(0, f);
            }
            var role = members.Count > 1 ? ArchiveRole.VolumeFirst : ArchiveRole.Normal;
            items.Add(new ArchiveItem(firstPath, role, members));
        }
        return items;
    }
}

/// <summary>自然排序：file2 排在 file10 之前，与资源管理器一致。</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (x is null || y is null) return string.Compare(x, y, StringComparison.Ordinal);
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                int si = i, sj = j;
                while (i < x.Length && char.IsDigit(x[i])) i++;
                while (j < y.Length && char.IsDigit(y[j])) j++;
                var a = x[si..i].TrimStart('0');
                var b = y[sj..j].TrimStart('0');
                if (a.Length != b.Length) return a.Length.CompareTo(b.Length);
                var c = string.CompareOrdinal(a, b);
                if (c != 0) return c;
            }
            else
            {
                var c = char.ToLowerInvariant(x[i]).CompareTo(char.ToLowerInvariant(y[j]));
                if (c != 0) return c;
                i++;
                j++;
            }
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}
