using System.Text.RegularExpressions;

namespace OnlyUnzip.Core;

/// <summary>解压前的自动改名：关键词规则、扩展名改正。</summary>
public static class Renamer
{
    public sealed record RenameOutcome(string Path, string? Note, bool Conflict);

    /// <summary>
    /// 按规则改写完整文件名（含扩展名），例如把“1.7z删除”改为“1.7z”。
    /// 目标文件名已存在时不改名，并标记冲突，由调用方跳过该文件。
    /// </summary>
    public static RenameOutcome ApplyKeywordRules(string path, IReadOnlyList<RenameRule> rules)
    {
        var name = Path.GetFileName(path);
        var newName = name;
        foreach (var rule in rules)
        {
            if (!rule.Enabled || string.IsNullOrEmpty(rule.Find)) continue;
            if (rule.IsRegex)
            {
                try { newName = Regex.Replace(newName, rule.Find, rule.Replace ?? string.Empty); }
                catch (ArgumentException) { }
            }
            else
            {
                newName = newName.Replace(rule.Find, rule.Replace ?? string.Empty, StringComparison.Ordinal);
            }
        }
        newName = newName.Trim();
        if (newName.Length == 0 || newName == name || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return new RenameOutcome(path, null, false);

        var dir = Path.GetDirectoryName(path)!;
        var dest = Path.Combine(dir, newName);
        var caseOnly = string.Equals(newName, name, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && FileOps.Exists(dest))
            return new RenameOutcome(path, $"改名为“{newName}”时目标已存在", true);
        File.Move(path, dest);
        return new RenameOutcome(dest, $"已改名：{name} → {newName}", false);
    }

    /// <summary>
    /// 扩展名改正：文件开头就是 7z、zip、rar 数据，但扩展名不是压缩格式时，统一改为 .7z。
    /// 不处理分卷文件名、不处理 Office 文档和安装包这类本身就是 zip 结构的文件。
    /// 是否真的能作为压缩包打开由调用方先用 7-Zip 确认。
    /// </summary>
    public static bool NeedsExtensionFix(string path)
    {
        var name = Path.GetFileName(path);
        if (ArchiveNaming.IsArchiveByName(name) || ArchiveNaming.IsExcluded(name)) return false;
        return ArchiveSignature.Detect(path) is ArchiveSignature.Format.SevenZip
            or ArchiveSignature.Format.Zip or ArchiveSignature.Format.Rar;
    }

    public static RenameOutcome FixExtension(string path)
    {
        var name = Path.GetFileName(path);
        var ext = Path.GetExtension(name);
        var title = ext.Length > 0 && ext.Length < name.Length ? name[..^ext.Length] : name;
        var newName = title + ".7z";
        var dir = Path.GetDirectoryName(path)!;
        var dest = Path.Combine(dir, newName);
        if (FileOps.Exists(dest))
            return new RenameOutcome(path, $"扩展名改正跳过：“{newName}”已存在", false);
        File.Move(path, dest);
        return new RenameOutcome(dest, $"扩展名已改正：{name} → {newName}", false);
    }

    /// <summary>在文件标题的左侧或右侧插入文本，分卷组的每个文件一起处理。返回新的成员列表。</summary>
    public static List<string> InsertText(IEnumerable<string> files, string text, TextPosition position)
    {
        var result = new List<string>();
        foreach (var file in files)
        {
            if (!File.Exists(file) || string.IsNullOrEmpty(text))
            {
                result.Add(file);
                continue;
            }
            var name = Path.GetFileName(file);
            var title = ArchiveNaming.GetTitle(name);
            var rest = name[title.Length..];
            var newName = position == TextPosition.Left ? text + title + rest : title + text + rest;
            result.Add(newName == name ? file : FileOps.RenameFile(file, newName));
        }
        return result;
    }

    /// <summary>把密码写入文件名，格式为 左侧文本 + 密码 + 右侧文本，与文件名之间至少留一个空格。</summary>
    public static List<string> WritePassword(IEnumerable<string> files, string password, AppSettings s)
    {
        if (string.IsNullOrEmpty(password) || password == Constants.FakePassword) return files.ToList();
        var left = s.WriteLeftText;
        var right = s.WriteRightText;
        if (s.WritePosition == TextPosition.Left && right.Length == 0) right = " ";
        if (s.WritePosition == TextPosition.Right && left.Length == 0) left = " ";
        return InsertText(files, left + password + right, s.WritePosition);
    }
}
