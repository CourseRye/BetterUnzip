using System.Globalization;
using System.Text.RegularExpressions;

namespace OnlyUnzip.Core;

/// <summary>迁移旧版（Python 版 2.x）的设置、密码本和历史记录。</summary>
public static class LegacyMigrator
{
    public sealed record Report(bool Settings, int Passwords, int History, List<string> Messages)
    {
        public override string ToString()
        {
            var parts = new List<string>();
            if (Settings) parts.Add("设置");
            if (Passwords > 0) parts.Add($"密码 {Passwords} 条");
            if (History > 0) parts.Add($"历史记录 {History} 条");
            var main = parts.Count == 0 ? "没有找到可导入的旧版数据" : "已导入：" + string.Join("，", parts);
            return Messages.Count == 0 ? main : main + "。" + string.Join("；", Messages);
        }
    }

    public static bool HasLegacyData(string dir) =>
        File.Exists(Path.Combine(dir, "setting.ini")) || File.Exists(Path.Combine(dir, "password.pkl")) ||
        File.Exists(Path.Combine(dir, "history.txt"));

    /// <summary>从旧版程序目录导入全部数据。</summary>
    public static Report Migrate(string legacyDir, SettingsStore settings, PasswordStore passwords, HistoryStore history)
    {
        var messages = new List<string>();
        var settingsDone = false;
        var ini = Path.Combine(legacyDir, "setting.ini");
        if (File.Exists(ini))
        {
            try
            {
                var current = settings.Snapshot();
                ApplyIni(ParseIni(PasswordImport.ReadTextFile(ini)), current);
                current.LegacyMigrated = true;
                settings.Replace(current);
                settingsDone = true;
            }
            catch (Exception e) when (e is IOException or FormatException)
            {
                messages.Add("设置导入失败：" + e.Message);
            }
        }

        var pwCount = 0;
        var pkl = Path.Combine(legacyDir, "password.pkl");
        if (File.Exists(pkl))
        {
            if (LegacyPickleReader.TryReadPasswords(pkl, out var entries))
            {
                passwords.Import(entries);
                pwCount = entries.Count;
            }
            else
            {
                messages.Add("密码本格式无法识别");
            }
        }

        var records = new List<HistoryRecord>();
        var historyFile = Path.Combine(legacyDir, "history.txt");
        if (File.Exists(historyFile)) records.AddRange(ParseHistory(PasswordImport.ReadTextFile(historyFile)));
        var cacheDir = Path.Combine(legacyDir, "history_cache");
        if (Directory.Exists(cacheDir))
            foreach (var f in Directory.GetFiles(cacheDir, "*.txt"))
                records.AddRange(ParseHistory(PasswordImport.ReadTextFile(f)));
        records = records
            .GroupBy(r => (r.Time, r.FilePath, r.ResultText))
            .Select(g => g.First())
            .OrderBy(r => r.Time)
            .ToList();
        if (records.Count > 0) history.AddRange(records);

        if (!settingsDone) settings.Update(s => s.LegacyMigrated = true);
        return new Report(settingsDone, pwCount, records.Count, messages);
    }

    public static Dictionary<string, Dictionary<string, string>> ParseIni(string text)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? section = null;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                result[line[1..^1]] = section;
                continue;
            }
            if (section is null) continue;
            var idx = line.IndexOf('=');
            if (idx < 0) continue;
            section[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }
        return result;
    }

    public static void ApplyIni(Dictionary<string, Dictionary<string, string>> ini, AppSettings s)
    {
        string? Get(string section, string key) =>
            ini.TryGetValue(section, out var sec) && sec.TryGetValue(key, out var v) ? v : null;
        bool? Bool(string section, string key) => Get(section, key) switch
        {
            "True" => true,
            "False" => false,
            _ => null,
        };
        TextPosition? Pos(string section, string key) => Get(section, key) switch
        {
            "左端" or "left" => TextPosition.Left,
            "右端" or "right" => TextPosition.Right,
            _ => null,
        };

        s.Mode = Get("ModelArchive", "model") switch { "extract" => ArchiveMode.Extract, "test" => ArchiveMode.Test, _ => s.Mode };
        s.PreFilterMode = Get("ModelPreFilter", "model") switch
        {
            "blacklist" => PreFilterMode.BlackList,
            "whitelist" => PreFilterMode.WhiteList,
            "default" => PreFilterMode.Default,
            _ => s.PreFilterMode,
        };
        if (Get("ModelPreFilter", "black_list") is { } black) s.BlackList = SplitRules(black, "||");
        if (Get("ModelPreFilter", "white_list") is { } white) s.WhiteList = SplitRules(white, "||");
        s.TryUnknownFiletype = Bool("TryUnknownFiletype", "is_enable") ?? s.TryUnknownFiletype;
        s.ReadPasswordFromFilename = Bool("ReadPasswordFromFilename", "is_enable") ?? s.ReadPasswordFromFilename;

        s.WritePasswordToFilenameOnTest = Bool("WriteFilename", "is_enable") ?? s.WritePasswordToFilenameOnTest;
        s.WriteLeftText = Get("WriteFilename", "left_word") ?? s.WriteLeftText;
        s.WriteRightText = Get("WriteFilename", "right_word") ?? s.WriteRightText;
        s.WritePosition = Pos("WriteFilename", "position") ?? s.WritePosition;

        s.ExtractMode = Get("ModelExtract", "model") switch
        {
            "smart" => ExtractMode.Smart,
            "same_folder" => ExtractMode.SameFolder,
            "direct" => ExtractMode.Direct,
            _ => s.ExtractMode,
        };
        s.RecursiveExtract = Bool("RecursiveExtract", "is_enable") ?? s.RecursiveExtract;

        s.AfterSuccessEnabled = Bool("ProcessFileAfterExtractSuccess", "is_enable") ?? s.AfterSuccessEnabled;
        s.DeleteSourceOnSuccess = Bool("DeleteFile", "is_enable") ?? s.DeleteSourceOnSuccess;
        s.MoveSourceOnSuccess = Bool("MoveOriginFileAfterSuccess", "is_enable") ?? s.MoveSourceOnSuccess;
        s.MoveSourceOnSuccessPath = Get("MoveOriginFileAfterSuccess", "path") ?? s.MoveSourceOnSuccessPath;
        s.WritePasswordOnSuccess = Bool("WriteFilenameAfterExtractSuccess", "is_enable") ?? s.WritePasswordOnSuccess;
        s.InsertTextOnSuccess = Bool("InsertCharToFilenameAfterSuccess", "is_enable") ?? s.InsertTextOnSuccess;
        s.InsertTextOnSuccessText = Get("InsertCharToFilenameAfterSuccess", "char") ?? s.InsertTextOnSuccessText;
        s.InsertTextOnSuccessPosition = Pos("InsertCharToFilenameAfterSuccess", "position") ?? s.InsertTextOnSuccessPosition;

        s.AfterFailureEnabled = Bool("ProcessFileAfterExtractFailure", "is_enable") ?? s.AfterFailureEnabled;
        s.MoveSourceOnFailure = Bool("MoveOriginFileAfterFailure", "is_enable") ?? s.MoveSourceOnFailure;
        s.MoveSourceOnFailurePath = Get("MoveOriginFileAfterFailure", "path") ?? s.MoveSourceOnFailurePath;
        s.InsertTextOnFailure = Bool("InsertCharToFilenameAfterFailure", "is_enable") ?? s.InsertTextOnFailure;
        s.InsertTextOnFailureText = Get("InsertCharToFilenameAfterFailure", "char") ?? s.InsertTextOnFailureText;
        s.InsertTextOnFailurePosition = Pos("InsertCharToFilenameAfterFailure", "position") ?? s.InsertTextOnFailurePosition;

        s.CoverMode = Get("ModelCover", "model") switch
        {
            "跳过重复文件" or "skip" => CoverMode.Skip,
            "覆盖重复文件" or "overwrite" => CoverMode.Overwrite,
            "重命名新文件" or "rename_new" => CoverMode.RenameNew,
            "重命名旧文件" or "rename_old" => CoverMode.RenameOld,
            _ => s.CoverMode,
        };
        s.BreakFolderEnabled = Bool("BreakFolder", "is_enable") ?? s.BreakFolderEnabled;
        s.BreakFolderMode = Get("BreakFolder", "model") switch
        {
            "移动底层文件夹" or "move_bottom" => BreakFolderMode.MoveBottom,
            "移动到顶层目录" or "move_to_top" => BreakFolderMode.MoveToTop,
            "仅移动文件" or "move_files" => BreakFolderMode.MoveFiles,
            _ => s.BreakFolderMode,
        };
        s.OutputFolderEnabled = Bool("ExtractOutputFolder", "is_enable") ?? s.OutputFolderEnabled;
        s.OutputFolder = Get("ExtractOutputFolder", "path") ?? s.OutputFolder;
        s.FilterEnabled = Bool("ExtractFilter", "is_enable") ?? s.FilterEnabled;
        if (Get("ExtractFilter", "rules") is { } rules) s.FilterRules = SplitRules(rules, "丨");
        // 旧版的 7-Zip 路径只有在用户自定义过时才迁移，默认路径由新版自己决定
        if (Get("7ZipPath", "filepath") is { Length: > 0 } sevenZip && File.Exists(sevenZip)) s.SevenZipPath = sevenZip;
        s.TopMost = Bool("TopWindow", "is_enable") ?? s.TopMost;
    }

    private static List<string> SplitRules(string value, string separator) =>
        value.Split(separator, StringSplitOptions.RemoveEmptyEntries).Select(r => r.Trim()).Where(r => r.Length > 0).ToList();

    private static readonly Regex FieldRegex = new(@"^(文件路径|处理结果|文件密码|是否完成解压|处理时间)[:：](.*)$", RegexOptions.Multiline);

    /// <summary>解析旧版历史文本：每条记录五行，用 20 个减号分隔。</summary>
    public static List<HistoryRecord> ParseHistory(string text)
    {
        var list = new List<HistoryRecord>();
        foreach (var block in text.Replace("\r", "").Split(new string('-', 20)))
        {
            var fields = new Dictionary<string, string>();
            foreach (Match m in FieldRegex.Matches(block)) fields[m.Groups[1].Value] = m.Groups[2].Value.Trim();
            if (!fields.TryGetValue("文件路径", out var path) || path.Length == 0) continue;
            var resultText = fields.GetValueOrDefault("处理结果", string.Empty);
            var time = DateTime.TryParseExact(fields.GetValueOrDefault("处理时间", string.Empty), "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : DateTime.MinValue;
            if (time == DateTime.MinValue) continue;
            list.Add(new HistoryRecord
            {
                Time = time,
                FilePath = path,
                ResultText = resultText,
                State = resultText == "成功" ? ResultState.Success : resultText == "跳过" ? ResultState.Skip : ResultState.Fail,
                Password = fields.GetValueOrDefault("文件密码", string.Empty),
                ExtractPath = null,
                Mode = fields.GetValueOrDefault("是否完成解压") == "是" ? "解压" : "测试",
                Detail = "从旧版导入",
            });
        }
        return list;
    }
}
