using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnlyUnzip.Core;

/// <summary>关键词改名规则：在完整文件名中查找并替换，替换内容为空即删除。</summary>
public sealed class RenameRule
{
    public string Find { get; set; } = string.Empty;
    public string Replace { get; set; } = string.Empty;
    public bool IsRegex { get; set; }
    public bool Enabled { get; set; } = true;
}

/// <summary>全部设置项。字段默认值与旧版保持一致。</summary>
public sealed class AppSettings
{
    // 通用
    public ArchiveMode Mode { get; set; } = ArchiveMode.Test;
    public PreFilterMode PreFilterMode { get; set; } = PreFilterMode.Default;
    public List<string> BlackList { get; set; } = DefaultBlackList();
    public List<string> WhiteList { get; set; } = DefaultWhiteList();
    public bool TryUnknownFiletype { get; set; }
    public bool ReadPasswordFromFilename { get; set; }
    public string SevenZipPath { get; set; } = string.Empty;
    /// <summary>zip 文件名编码：auto 为自动识别，system 为系统默认，其余为代码页数字。</summary>
    public string ZipCodePage { get; set; } = "auto";
    public bool TopMost { get; set; }

    // 测试模式与通用的“密码写入文件名”格式
    public bool WritePasswordToFilenameOnTest { get; set; }
    public string WriteLeftText { get; set; } = string.Empty;
    public string WriteRightText { get; set; } = string.Empty;
    public TextPosition WritePosition { get; set; } = TextPosition.Left;

    // 解压模式
    public ExtractMode ExtractMode { get; set; } = ExtractMode.Smart;
    public CoverMode CoverMode { get; set; } = CoverMode.Overwrite;
    public bool RecursiveExtract { get; set; }
    public bool OutputFolderEnabled { get; set; }
    public string OutputFolder { get; set; } = string.Empty;
    public bool FilterEnabled { get; set; }
    public List<string> FilterRules { get; set; } = new();
    public bool BreakFolderEnabled { get; set; }
    public BreakFolderMode BreakFolderMode { get; set; } = BreakFolderMode.MoveToTop;

    // 解压成功后
    public bool AfterSuccessEnabled { get; set; }
    public bool DeleteSourceOnSuccess { get; set; }
    public bool MoveSourceOnSuccess { get; set; }
    public string MoveSourceOnSuccessPath { get; set; } = string.Empty;
    public bool WritePasswordOnSuccess { get; set; }
    public bool InsertTextOnSuccess { get; set; }
    public string InsertTextOnSuccessText { get; set; } = string.Empty;
    public TextPosition InsertTextOnSuccessPosition { get; set; } = TextPosition.Left;

    // 解压失败后
    public bool AfterFailureEnabled { get; set; }
    public bool MoveSourceOnFailure { get; set; }
    public string MoveSourceOnFailurePath { get; set; } = string.Empty;
    public bool InsertTextOnFailure { get; set; }
    public string InsertTextOnFailureText { get; set; } = string.Empty;
    public TextPosition InsertTextOnFailurePosition { get; set; } = TextPosition.Left;

    // 自动改名
    public bool RenameRulesEnabled { get; set; }
    public List<RenameRule> RenameRules { get; set; } = new();
    public bool FixExtension { get; set; } = true;

    // 通知
    /// <summary>窗口不在前台时，处理完成后发系统通知。</summary>
    public bool NotifyWhenDone { get; set; } = true;

    // 监视文件夹
    public bool WatchEnabled { get; set; }
    public List<string> WatchFolders { get; set; } = new();
    public bool WatchIncludeSubfolders { get; set; }

    // 窗口
    public int WindowWidth { get; set; } = 520;
    public int WindowHeight { get; set; } = 640;

    /// <summary>是否已执行过旧版数据迁移。</summary>
    public bool LegacyMigrated { get; set; }

    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonFile.Options), JsonFile.Options)!;

    public static List<string> DefaultBlackList() => new()
    {
        @"\.xls$", @"\.xlsx$", @"\.xlsm$", @"\.doc$", @"\.docx$", @"\.docm$", @"\.ppt$", @"\.pptx$", @"\.pptm$",
        @"\.csv$", @"\.odt$", @"\.ods$", @"\.odp$", @"\.epub$", @"\.kmz$", @"\.cbz$", @"\.ipa$", @"\.jar$",
        @"\.war$", @"\.ear$", @"\.aar$", @"\.xpi$", @"\.crx$", @"\.vsix$", @"\.nupkg$", @"\.whl$", @"\.apk$",
        @"\.exe$", @"\.appx$", @"\.msix$", @"\.aab$", @"\.xapk$", @"\.vpk$", @"\.pck$", @"\.ba2$", @"\.love$",
        @"\.mcpack$", @"\.mcworld$", @"\.bsa$", @"\.mpq$", @"\.sav$", @"\.dat$", @"\.pak$", @"\.quicksave$",
        @"\.autosave$",
    };

    public static List<string> DefaultWhiteList() => new()
    {
        @"\.zip$", @"\.xz$", @"\.7z$", @"\.rar$", @"\.tar$", @"\.iso$", @"\.gz$", @"\.arj$", @"\.cramfs$",
        @"\.bzip2$", @"\.cab$", @"\.dmg$", @"\.wim$", @"\.gzip$", @"\.chm$", @"\.ext$", @"\.ar$", @"\.cpio$",
        @"\.\d+$", @"\.part\d+$", @"\.z\d+$",
    };
}

/// <summary>JSON 文件读写，写入时先写临时文件再替换，避免断电或崩溃导致文件损坏。</summary>
public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, Options);
        }
        catch (JsonException)
        {
            // 文件损坏时保留一份副本，避免下次保存覆盖掉可人工恢复的数据
            TryCopy(path, path + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
            return null;
        }
    }

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, Options);
            stream.Flush(true);
        }
        File.Move(temp, path, overwrite: true);
    }

    private static void TryCopy(string from, string to)
    {
        try { File.Copy(from, to, overwrite: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>设置的读取与保存，线程安全。</summary>
public sealed class SettingsStore
{
    private readonly string _path;
    private readonly object _lock = new();
    private AppSettings _current;

    public SettingsStore(string path)
    {
        _path = path;
        _current = JsonFile.Read<AppSettings>(path) ?? new AppSettings();
    }

    public event Action? Changed;

    /// <summary>返回当前设置的副本，任务开始时取一份快照，处理中途修改设置不会影响正在处理的文件。</summary>
    public AppSettings Snapshot()
    {
        lock (_lock) return _current.Clone();
    }

    public void Update(Action<AppSettings> change)
    {
        lock (_lock)
        {
            change(_current);
            JsonFile.Write(_path, _current);
        }
        Changed?.Invoke();
    }

    public void Replace(AppSettings settings)
    {
        lock (_lock)
        {
            _current = settings;
            JsonFile.Write(_path, _current);
        }
        Changed?.Invoke();
    }
}
