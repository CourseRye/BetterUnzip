using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnlyUnzip.Core;

/// <summary>解压后的整理方式。两种都会放进与压缩包同名的文件夹。</summary>
public enum ExtractLayoutMode
{
    /// <summary>去掉只套了一层又一层的空壳文件夹，保留真正的目录结构。</summary>
    Tidy,
    /// <summary>所有文件拉到同一层，子文件夹删除，重名的自动编号。</summary>
    Flatten,
}

/// <summary>全部设置项。界面上能改的只有这几项，其余行为由程序自动决定。</summary>
public sealed class AppSettings
{
    /// <summary>
    /// 处理模式。界面上不再提供“只找密码”，仅供内部和测试使用。
    /// 不沿用旧名 Mode：旧版设置文件里默认存的是 Test，沿用会让新版悄悄只找密码。
    /// </summary>
    public ArchiveMode RunMode { get; set; } = ArchiveMode.Extract;
    public bool TopMost { get; set; }

    public ExtractLayoutMode Layout { get; set; } = ExtractLayoutMode.Tidy;
    /// <summary>解压出的压缩包继续解压。换了新名字，让旧设置文件里默认关闭的值不再生效，默认开启。</summary>
    public bool ExtractNested { get; set; } = true;
    public bool FilterEnabled { get; set; }
    public List<string> FilterRules { get; set; } = new() { "*.txt", "*.html" };

    // 监视文件夹
    public bool WatchEnabled { get; set; }
    public List<string> WatchFolders { get; set; } = new();
    public bool WatchIncludeSubfolders { get; set; }

    // 窗口
    public int WindowWidth { get; set; } = 520;
    public int WindowHeight { get; set; } = 640;

    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonFile.Options), JsonFile.Options)!;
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
