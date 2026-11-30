using System.Text;
using System.Text.RegularExpressions;

namespace OnlyUnzip.Core;

/// <summary>密码本中的一条记录。</summary>
public sealed class PasswordEntry
{
    public string Password { get; set; } = string.Empty;
    public DateTime AddTime { get; set; } = DateTime.Now;
    public DateTime LastUseTime { get; set; } = DateTime.Now;
    public int UseCount { get; set; }

    /// <summary>界面显示用。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string LastUseText => LastUseTime.ToString("yyyy-MM-dd");
}

/// <summary>
/// 密码本。以 JSON 保存，写入采用先写临时文件再替换的方式，避免中途崩溃损坏文件。
/// 排序规则与旧版一致：使用次数多的在前，次数相同按最后使用时间。
/// </summary>
public sealed class PasswordStore
{
    private readonly string _path;
    private readonly string _backupDir;
    private readonly object _lock = new();
    private readonly Dictionary<string, PasswordEntry> _entries = new(StringComparer.Ordinal);
    private List<string>? _orderedCache;

    public PasswordStore(string path, string backupDir)
    {
        _path = path;
        _backupDir = backupDir;
        var list = JsonFile.Read<List<PasswordEntry>>(path);
        if (list is not null)
            foreach (var e in list.Where(e => !string.IsNullOrEmpty(e.Password)))
                _entries[e.Password] = e;
    }

    public event Action? Changed;

    public int Count { get { lock (_lock) return _entries.Count; } }

    public IReadOnlyList<string> GetOrdered()
    {
        lock (_lock)
        {
            _orderedCache ??= _entries.Values
                .OrderByDescending(e => e.UseCount)
                .ThenByDescending(e => e.LastUseTime)
                .Select(e => e.Password)
                .ToList();
            return _orderedCache;
        }
    }

    public IReadOnlyList<PasswordEntry> GetEntries()
    {
        lock (_lock)
            return GetOrdered().Select(p => Clone(_entries[p])).ToList();
    }

    public bool Contains(string password)
    {
        lock (_lock) return _entries.ContainsKey(password);
    }

    /// <summary>添加密码，已存在的只更新最后使用时间。返回新增的数量。</summary>
    public int Add(IEnumerable<string> passwords)
    {
        int added = 0;
        lock (_lock)
        {
            foreach (var pw in passwords)
            {
                if (string.IsNullOrEmpty(pw) || pw == Constants.FakePassword) continue;
                if (_entries.TryGetValue(pw, out var e))
                {
                    e.LastUseTime = DateTime.Now;
                }
                else
                {
                    _entries[pw] = new PasswordEntry { Password = pw };
                    added++;
                }
            }
            SaveLocked();
        }
        Changed?.Invoke();
        return added;
    }

    /// <summary>导入旧版密码本记录，保留使用次数和时间。</summary>
    public void Import(IEnumerable<PasswordEntry> entries)
    {
        lock (_lock)
        {
            foreach (var e in entries.Where(e => !string.IsNullOrEmpty(e.Password) && e.Password != Constants.FakePassword))
            {
                if (_entries.TryGetValue(e.Password, out var existing))
                {
                    existing.UseCount = Math.Max(existing.UseCount, e.UseCount);
                    if (e.LastUseTime > existing.LastUseTime) existing.LastUseTime = e.LastUseTime;
                    if (e.AddTime < existing.AddTime) existing.AddTime = e.AddTime;
                }
                else
                {
                    _entries[e.Password] = Clone(e);
                }
            }
            SaveLocked();
        }
        Changed?.Invoke();
    }

    public void IncreaseUseCount(IEnumerable<string> passwords)
    {
        lock (_lock)
        {
            foreach (var pw in passwords)
            {
                if (string.IsNullOrEmpty(pw) || pw == Constants.FakePassword) continue;
                if (!_entries.TryGetValue(pw, out var e))
                {
                    e = new PasswordEntry { Password = pw };
                    _entries[pw] = e;
                }
                e.UseCount++;
                e.LastUseTime = DateTime.Now;
            }
            SaveLocked();
        }
        Changed?.Invoke();
    }

    public void Delete(IEnumerable<string> passwords)
    {
        lock (_lock)
        {
            Backup();
            foreach (var pw in passwords) _entries.Remove(pw);
            SaveLocked();
        }
        Changed?.Invoke();
    }

    public string ExportText()
    {
        return string.Join(Environment.NewLine, GetOrdered());
    }

    /// <summary>修改密码本前备份一份，最多保留 20 份。</summary>
    public void Backup()
    {
        lock (_lock)
        {
            if (!File.Exists(_path)) return;
            Directory.CreateDirectory(_backupDir);
            var name = $"passwords_{DateTime.Now:yyyy-MM-dd_HH.mm.ss.fff}.json";
            File.Copy(_path, Path.Combine(_backupDir, name), overwrite: true);
            foreach (var old in Directory.GetFiles(_backupDir, "passwords_*.json").OrderByDescending(f => f).Skip(20))
                File.Delete(old);
        }
    }

    private void SaveLocked()
    {
        _orderedCache = null;
        JsonFile.Write(_path, _entries.Values.ToList());
    }

    private static PasswordEntry Clone(PasswordEntry e) => new()
    {
        Password = e.Password, AddTime = e.AddTime, LastUseTime = e.LastUseTime, UseCount = e.UseCount,
    };
}

/// <summary>从文件名中提取可能的密码。</summary>
public static class FilenamePasswords
{
    // 与旧版规则一致，修正了“规则要求后面必须有空格，导致位于文件名末尾时提取不到”的问题
    private static readonly Regex[] Patterns =
    {
        new(@"#(.+?)(?=\s|$)"),
        new(@"@(.+?)(?=\s|$)"),
        new(@"【(.*?)】"),
        new(@"\[(.*?)\]"),
        new(@"\((.*?)\)"),
        new(@"（(.*?)）"),
        new(@"解压密码[:：]?\s*(\S+?)(?=\s|$)"),
        new(@"解压码[:：]?\s*(\S+?)(?=\s|$)"),
        new(@"密码[:：]?\s*(\S+?)(?=\s|$)"),
        new(@"pw[:：]?\s*(\S+?)(?=\s|$)", RegexOptions.IgnoreCase),
    };

    /// <param name="title">去掉扩展名的文件名</param>
    public static List<string> Extract(string title)
    {
        var result = new List<string>();
        void Add(string s)
        {
            s = s.Trim();
            if (s.Length > 0 && !result.Contains(s)) result.Add(s);
        }
        foreach (var p in Patterns)
            foreach (Match m in p.Matches(title))
                Add(m.Groups[1].Value);
        var parts = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0)
        {
            Add(parts[0]);
            Add(parts[^1]);
        }
        return result;
    }
}

/// <summary>从用户拖入的文件中读取密码：旧版密码本、ini、txt。</summary>
public static class PasswordImport
{
    public static List<string> ParseText(string text)
    {
        // 与旧版一致：每行一个密码；两端有空格时，原样和去空格后的版本都加入
        var result = new List<string>();
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            if (raw.Trim().Length == 0) continue;
            if (!result.Contains(raw)) result.Add(raw);
        }
        foreach (var raw in result.ToList())
        {
            var trimmed = raw.Trim();
            if (!result.Contains(trimmed)) result.Add(trimmed);
        }
        return result;
    }

    public static List<string> ReadFromFiles(IEnumerable<string> files)
    {
        var result = new List<string>();
        foreach (var file in files.Where(File.Exists))
        {
            IEnumerable<string> found;
            if (LegacyPickleReader.TryReadPasswords(file, out var entries))
                found = entries.Select(e => e.Password);
            else if (TryReadIni(file, out var sections))
                found = sections;
            else
                found = ParseText(ReadTextFile(file)).Select(p => p.Trim()).Where(p => p.Length > 0);
            foreach (var pw in found)
                if (!result.Contains(pw)) result.Add(pw);
        }
        return result;
    }

    /// <summary>读取文本文件，优先 UTF-8，失败时按 GBK。</summary>
    public static string ReadTextFile(string file)
    {
        var bytes = File.ReadAllBytes(file);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(936).GetString(bytes);
        }
    }

    private static bool TryReadIni(string file, out List<string> sections)
    {
        sections = new List<string>();
        if (!file.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var line in ReadTextFile(file).Replace("\r", "").Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith('[') && t.EndsWith(']') && t.Length > 2) sections.Add(t[1..^1]);
        }
        return sections.Count > 0;
    }
}
