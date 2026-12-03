using System.Collections.Concurrent;

namespace OnlyUnzip.Core;

public enum TaskSource { User, CommandLine, Watch, Recursive }

/// <summary>一轮任务（从开始到全部完成，含递归解压）的统计。</summary>
public sealed class RunSummary
{
    public int Success { get; set; }
    public int Fail { get; set; }
    public int Skip { get; set; }
    public int Total => Success + Fail + Skip;
    public bool Stopped { get; set; }
    public TimeSpan Elapsed { get; set; }
    /// <summary>停止时还没处理完的路径，用来“继续剩下的”。</summary>
    public List<string> Remaining { get; } = new();
    public Dictionary<string, int> ByResult { get; } = new();

    public override string ToString()
    {
        // 只列出失败的具体原因，成功和跳过已经在前面统计
        var detail = string.Join("，", ByResult.Where(kv => kv.Key is not ("成功" or "跳过")).Select(kv => $"{kv.Key} {kv.Value}"));
        return $"成功 {Success}，失败 {Fail}，跳过 {Skip}" + (detail.Length > 0 ? $"（{detail}）" : string.Empty);
    }
}

/// <summary>
/// 任务引擎：维护任务队列，逐个处理压缩文件。
/// 与旧版不同，任务进行中可以继续拖入，新文件排到队尾；递归解压的文件排到队首。
/// </summary>
public sealed class TaskEngine : IProgressSink
{
    /// <summary>Mode 为空时使用设置里的模式。</summary>
    private sealed record Batch(List<string> Paths, TaskSource Source, int Depth, ArchiveMode? Mode = null);

    private const int MaxRecursiveDepth = 10;

    private readonly SettingsStore _settings;
    private readonly PasswordStore _passwords;
    private readonly HistoryStore _history;
    private readonly Func<AppSettings, string> _sevenZipPath;
    private readonly LinkedList<Batch> _queue = new();
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, DateTime> _touched = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _sessionPasswords = new();
    private CancellationTokenSource _stopNow = new();
    private bool _stopAfterCurrent;
    private Task? _worker;
    private RunSummary _summary = new();
    private DateTime _runStart;

    public TaskEngine(SettingsStore settings, PasswordStore passwords, HistoryStore history,
        Func<AppSettings, string> sevenZipPath)
    {
        _settings = settings;
        _passwords = passwords;
        _history = history;
        _sevenZipPath = sevenZipPath;
    }

    // ---------- 事件，均在后台线程触发，界面需要自行切回界面线程 ----------
    public event Action? RunStarted;
    public event Action<int, int, string>? ItemStarted;        // 序号，本批总数，文件
    public event Action<string>? StepChanged;
    public event Action<int, int, string>? PasswordProgressChanged;
    public event Action<int>? ExtractProgressChanged;
    public event Action<ArchiveItem, ArchiveMode>? ItemFinished;
    public event Action<RunSummary>? RunFinished;
    public event Action<string>? Notice;                       // 提示信息，例如没有需要处理的文件
    public event Action<Exception>? Error;
    public event Action<int>? QueueChanged;                    // 排队中的批次数

    /// <summary>临时密码，优先级仅次于本次运行中成功过的密码。</summary>
    public IReadOnlyList<string> TempPasswords { get; set; } = Array.Empty<string>();

    public bool IsBusy
    {
        get { lock (_lock) return _worker is { IsCompleted: false }; }
    }

    public int QueuedBatches
    {
        get { lock (_lock) return _queue.Count; }
    }

    /// <param name="mode">本批文件的处理方式；为空时使用设置里的模式</param>
    public void Enqueue(IEnumerable<string> paths, TaskSource source = TaskSource.User, ArchiveMode? mode = null)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (list.Count == 0) return;
        lock (_lock)
        {
            _queue.AddLast(new Batch(list, source, 0, mode));
            EnsureWorkerLocked();
        }
        QueueChanged?.Invoke(QueuedBatches);
    }

    /// <summary>
    /// 立即停止：结束当前的 7-Zip 进程，清空队列。
    /// 正在解压的内容在临时文件夹里，会被删掉，不会留下半成品。
    /// 没处理的文件记在本轮统计的 Remaining 里，可以继续。
    /// </summary>
    public void StopNow()
    {
        lock (_lock)
        {
            if (_worker is null) return;
            KeepQueuedLocked();
            _stopNow.Cancel();
        }
        QueueChanged?.Invoke(0);
    }

    /// <summary>当前文件处理完成后停止，其余同 StopNow。</summary>
    public void StopAfterCurrent()
    {
        lock (_lock)
        {
            if (_worker is null) return;
            KeepQueuedLocked();
            _stopAfterCurrent = true;
        }
        QueueChanged?.Invoke(0);
    }

    private void KeepQueuedLocked()
    {
        foreach (var b in _queue) _summary.Remaining.AddRange(b.Paths);
        _queue.Clear();
    }

    private void KeepRemaining(IEnumerable<string> paths)
    {
        lock (_lock) _summary.Remaining.AddRange(paths);
    }

    /// <summary>监视文件夹用：判断路径是否是本程序最近改名、解压或移动产生的，避免重复处理。</summary>
    public bool IsRecentlyTouched(string path)
    {
        var full = Path.GetFullPath(path);
        foreach (var (p, time) in _touched)
        {
            if (DateTime.Now - time > TimeSpan.FromMinutes(5))
            {
                _touched.TryRemove(p, out _);
                continue;
            }
            if (FileOps.IsSubPath(p, full)) return true;
        }
        return false;
    }

    private void Touch(string? path)
    {
        if (!string.IsNullOrEmpty(path)) _touched[Path.GetFullPath(path)] = DateTime.Now;
    }

    private void EnsureWorkerLocked()
    {
        if (_worker is { IsCompleted: false }) return;
        _stopNow = new CancellationTokenSource();
        _stopAfterCurrent = false;
        _summary = new RunSummary();
        _runStart = DateTime.Now;
        _worker = Task.Run(RunLoopAsync);
    }

    private async Task RunLoopAsync()
    {
        RunStarted?.Invoke();
        try
        {
            while (true)
            {
                Batch? batch;
                lock (_lock)
                {
                    if (_queue.Count == 0 || _stopAfterCurrent || _stopNow.IsCancellationRequested) break;
                    batch = _queue.First!.Value;
                    _queue.RemoveFirst();
                }
                QueueChanged?.Invoke(QueuedBatches);
                try
                {
                    await ProcessBatchAsync(batch).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    Error?.Invoke(e);
                }
            }
        }
        finally
        {
            RunSummary finished;
            lock (_lock)
            {
                _summary.Stopped = _stopNow.IsCancellationRequested || _stopAfterCurrent;
                _summary.Elapsed = DateTime.Now - _runStart;
                finished = _summary;
                _worker = null;
            }
            RunFinished?.Invoke(finished);
            // 终止后用户又拖入了新文件：开始新的一轮
            lock (_lock)
            {
                if (_queue.Count > 0) EnsureWorkerLocked();
            }
        }
    }

    private async Task ProcessBatchAsync(Batch batch)
    {
        var s = _settings.Snapshot();
        if (batch.Mode is { } mode) s.RunMode = mode;
        var client = new SevenZipClient(_sevenZipPath(s));
        if (!client.IsAvailable)
        {
            Notice?.Invoke("找不到 7-Zip，请重新下载 BetterUnzip");
            return;
        }

        Step("准备");
        var files = FileCollector.ExpandPaths(batch.Paths);
        var items = FileCollector.Group(files.Where(FileCollector.IsArchive));
        if (items.Count == 0)
        {
            if (batch.Source is TaskSource.User or TaskSource.CommandLine)
                Notice?.Invoke("没有找到压缩包");
            return;
        }

        var extractedForRecursion = new List<string>();
        for (var index = 0; index < items.Count; index++)
        {
            if (_stopNow.IsCancellationRequested || _stopAfterCurrent)
            {
                KeepRemaining(items.Skip(index).Select(i => i.FilePath));
                break;
            }
            var item = items[index];
            ItemStarted?.Invoke(index + 1, items.Count, item.FilePath);
            var processor = new ArchiveProcessor(client, s, this);
            var list = BuildCandidates();
            try
            {
                var (result, main, all, nested) = await processor.ProcessAsync(item, list, _stopNow.Token).ConfigureAwait(false);
                item.Result = result;
                item.ExtractPath = main;
                foreach (var p in all) Touch(p);
                // 解压时已经认出了哪些是压缩包，递归时只处理它们，不再把解出的每个文件都打开看一遍
                if (result.IsSuccess && s.RunMode == ArchiveMode.Extract) extractedForRecursion.AddRange(nested ?? all);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                item.Result = ArchiveResult.Fail(ResultKind.UnknownError, e.Message);
            }

            // 停止时被打断的这个文件也算没处理完
            if (item.Result.Kind == ResultKind.UserStopped) KeepRemaining(new[] { item.FilePath });
            PostProcess(item, s);
            Finish(item, s);
        }

        if (s.RunMode != ArchiveMode.Extract || !s.ExtractNested || extractedForRecursion.Count == 0 ||
            batch.Depth >= MaxRecursiveDepth) return;
        if (_stopNow.IsCancellationRequested || _stopAfterCurrent)
            KeepRemaining(extractedForRecursion);
        else
            lock (_lock) _queue.AddFirst(new Batch(extractedForRecursion, TaskSource.Recursive, batch.Depth + 1, ArchiveMode.Extract));
    }

    /// <summary>候选密码顺序：本次运行中成功过的 → 临时密码 → 密码本（使用次数多的在前）。</summary>
    private List<string> BuildCandidates()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { Constants.FakePassword, string.Empty };
        void AddRange(IEnumerable<string> pws)
        {
            foreach (var pw in pws)
                if (pw is not null && seen.Add(pw)) result.Add(pw);
        }
        lock (_sessionPasswords) AddRange(_sessionPasswords.ToList());
        AddRange(TempPasswords);
        AddRange(_passwords.GetOrdered());
        return result;
    }

    /// <summary>
    /// 解压成功后把压缩包移到回收站；失败时不动。
    /// 网络位置和 U 盘没有回收站，系统会直接永久删除，这时保留压缩包并说明。
    /// </summary>
    private static void PostProcess(ArchiveItem item, AppSettings s)
    {
        if (s.RunMode != ArchiveMode.Extract || !item.Result.IsSuccess) return;
        if (!FileOps.HasRecycleBin(item.FilePath))
        {
            item.Notes.Add("这个位置没有回收站，压缩包已保留");
            return;
        }
        try
        {
            FileOps.DeleteToRecycleBin(item.Members);
            item.SourceRecycled = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            item.Notes.Add("压缩包没能移到回收站：" + e.Message);
        }
    }

    private void Finish(ArchiveItem item, AppSettings s)
    {
        item.FinishedAt = DateTime.Now;
        var r = item.Result;
        // 停止时被打断的文件不算失败，它记在“剩下的”里，可以继续
        if (r.Kind != ResultKind.UserStopped)
        {
            lock (_lock)
            {
                switch (r.State)
                {
                    case ResultState.Success: _summary.Success++; break;
                    case ResultState.Fail: _summary.Fail++; break;
                    default: _summary.Skip++; break;
                }
                var key = r.Kind == ResultKind.Skip ? "跳过" : r.Text;
                _summary.ByResult[key] = _summary.ByResult.GetValueOrDefault(key) + 1;
            }
        }

        if (r.IsSuccess && r.Password is { } pw && pw != Constants.FakePassword)
        {
            lock (_sessionPasswords)
            {
                _sessionPasswords.Remove(pw);
                _sessionPasswords.Insert(0, pw);
            }
            // 用上的密码都存进密码本，包括首页临时输入的密码
            _passwords.IncreaseUseCount(new[] { pw });
        }

        try { _history.Add(HistoryRecord.From(item, s.RunMode)); }
        catch (IOException) { }
        ItemFinished?.Invoke(item, s.RunMode);
    }

    // ---------- IProgressSink ----------
    public void Step(string text) => StepChanged?.Invoke(text);
    /// <summary>
    /// 试密码很快时每秒会有上千次进度，全部送到界面会拖慢界面线程；最多每 50 毫秒报告一次，最后一个总会报告。
    /// </summary>
    public void PasswordProgress(int index, int total, string password)
    {
        var now = Environment.TickCount64;
        if (index < total && now - Interlocked.Read(ref _lastPasswordProgress) < 50) return;
        Interlocked.Exchange(ref _lastPasswordProgress, now);
        PasswordProgressChanged?.Invoke(index, total, password);
    }

    private long _lastPasswordProgress;
    public void ExtractProgress(int percent) => ExtractProgressChanged?.Invoke(percent);
}
