using System.Collections.Concurrent;

namespace OnlyUnzip.Core;

/// <summary>
/// 监视文件夹：有新文件出现时，等文件大小稳定、且没有被其他程序占用（即下载或复制完成）后，再交给任务引擎。
/// 本程序自己改名、解压、移动产生的文件会被忽略，避免重复处理。
/// </summary>
public sealed class FolderWatcher : IDisposable
{
    private readonly TaskEngine _engine;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, (long Size, DateTime Seen, int Stable)> _pending =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _handled = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _timer;

    public FolderWatcher(TaskEngine engine)
    {
        _engine = engine;
    }

    /// <summary>检查间隔，测试时可调小。</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>文件大小连续多少次检查不变才认为写入完成。</summary>
    public int StableChecks { get; set; } = 2;

    public event Action<string>? Error;

    public IReadOnlyList<string> Folders => _watchers.Select(w => w.Path).ToList();

    public void Apply(AppSettings s)
    {
        Stop();
        if (!s.WatchEnabled) return;
        foreach (var folder in s.WatchFolders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var w = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true, // 各级子文件夹都监视；解压出来的文件会被忽略，不会重复处理
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                    InternalBufferSize = 64 * 1024,
                };
                w.Created += (_, e) => Track(e.FullPath);
                w.Renamed += (_, e) => Track(e.FullPath);
                w.Changed += (_, e) => Track(e.FullPath);
                w.Error += (_, e) => Error?.Invoke($"监视文件夹出错：{folder}，{e.GetException().Message}");
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
            {
                Error?.Invoke($"无法监视文件夹：{folder}，{e.Message}");
            }
        }
        if (_watchers.Count > 0) _timer = new Timer(_ => Check(), null, Interval, Interval);
    }

    private void Track(string path)
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith(Constants.TempFolderPrefix, StringComparison.Ordinal)) return;
        if (path.Contains(Path.DirectorySeparatorChar + Constants.TempFolderPrefix, StringComparison.Ordinal)) return;
        // 浏览器下载中的临时文件
        if (name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".download", StringComparison.OrdinalIgnoreCase)) return;
        if (!File.Exists(path)) return;
        _pending.AddOrUpdate(path, _ => (-1, DateTime.Now, 0), (_, v) => (v.Size, DateTime.Now, 0));
    }

    /// <summary>检查等待中的文件，写入完成的交给任务引擎。</summary>
    public void Check()
    {
        var ready = new List<string>();
        foreach (var (path, state) in _pending)
        {
            if (!File.Exists(path))
            {
                _pending.TryRemove(path, out _);
                continue;
            }
            long size;
            try { size = new FileInfo(path).Length; }
            catch (IOException) { continue; }
            var stable = size == state.Size ? state.Stable + 1 : 0;
            if (stable >= StableChecks && CanOpenExclusive(path))
            {
                _pending.TryRemove(path, out _);
                if (_engine.IsRecentlyTouched(path)) continue;
                if (_handled.TryGetValue(path, out var when) && DateTime.Now - when < TimeSpan.FromMinutes(5)) continue;
                _handled[path] = DateTime.Now;
                ready.Add(path);
            }
            else
            {
                _pending[path] = (size, state.Seen, stable);
            }
        }
        foreach (var old in _handled.Where(kv => DateTime.Now - kv.Value > TimeSpan.FromMinutes(10)).ToList())
            _handled.TryRemove(old.Key, out _);
        if (ready.Count > 0) _engine.Enqueue(ready, TaskSource.Watch, ArchiveMode.Extract);
    }

    private static bool CanOpenExclusive(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        _pending.Clear();
    }

    public void Dispose() => Stop();
}
