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

    /// <summary>立即终止：结束当前的 7-Zip 进程，清空队列。</summary>
    public void StopNow()
    {
        lock (_lock)
        {
            _queue.Clear();
            _stopNow.Cancel();
        }
        QueueChanged?.Invoke(0);
    }

    /// <summary>当前文件处理完成后终止，清空队列。</summary>
    public void StopAfterCurrent()
    {
        lock (_lock)
        {
            _queue.Clear();
            _stopAfterCurrent = true;
        }
        QueueChanged?.Invoke(0);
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
        if (batch.Mode is { } mode) s.Mode = mode;
        var client = new SevenZipClient(_sevenZipPath(s));
        if (!client.IsAvailable)
        {
            Notice?.Invoke($"7-Zip 路径无效：{client.ExePath}");
            return;
        }

        Step("搜索文件中...");
        var files = FileCollector.ExpandPaths(batch.Paths);
        var preSkipped = new List<ArchiveItem>();

        if (s.RenameRulesEnabled && s.RenameRules.Count > 0)
        {
            Step("按规则改名中...");
            for (var i = 0; i < files.Count; i++)
            {
                var r = Renamer.ApplyKeywordRules(files[i], s.RenameRules);
                if (r.Conflict)
                {
                    var skipped = new ArchiveItem(files[i], ArchiveRole.Normal, new[] { files[i] })
                    {
                        Result = ArchiveResult.Skip(r.Note),
                        FinishedAt = DateTime.Now,
                    };
                    preSkipped.Add(skipped);
                    files.RemoveAt(i--);
                    continue;
                }
                if (r.Path != files[i]) Touch(r.Path);
                files[i] = r.Path;
            }
        }

        var notes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (s.FixExtension)
        {
            for (var i = 0; i < files.Count; i++)
            {
                if (!Renamer.NeedsExtensionFix(files[i])) continue;
                Step("检查扩展名...");
                var probe = await client.ListAsync(files[i], Constants.FakePassword, null, _stopNow.Token)
                    .ConfigureAwait(false);
                if (probe.Result.Kind is not (ResultKind.Success or ResultKind.WrongPassword)) continue;
                var r = Renamer.FixExtension(files[i]);
                if (r.Note is not null) notes[r.Path] = r.Note;
                if (r.Path != files[i]) Touch(r.Path);
                files[i] = r.Path;
            }
        }

        Step("检查文件类型中...");
        var candidates = FileCollector.PreFilter(files, s);
        var archives = candidates.Where(f => FileCollector.IsArchive(f, s)).ToList();
        var items = FileCollector.Group(archives);
        foreach (var item in items)
            foreach (var m in item.Members)
                if (notes.TryGetValue(m, out var note)) item.Notes.Add(note);

        foreach (var skipped in preSkipped) Finish(skipped, s);

        if (items.Count == 0)
        {
            if (batch.Source is TaskSource.User or TaskSource.CommandLine && preSkipped.Count == 0)
                Notice?.Invoke("没有需要处理的压缩文件");
            return;
        }

        var extractedForRecursion = new List<string>();
        for (var index = 0; index < items.Count; index++)
        {
            if (_stopNow.IsCancellationRequested || _stopAfterCurrent) break;
            var item = items[index];
            ItemStarted?.Invoke(index + 1, items.Count, item.FilePath);
            var processor = new ArchiveProcessor(client, s, this);
            var list = BuildCandidates(item, s);
            try
            {
                var (result, main, all) = await processor.ProcessAsync(item, list, _stopNow.Token).ConfigureAwait(false);
                item.Result = result;
                item.ExtractPath = main;
                foreach (var p in all) Touch(p);
                if (result.IsSuccess && s.Mode == ArchiveMode.Extract) extractedForRecursion.AddRange(all);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                item.Result = ArchiveResult.Fail(ResultKind.UnknownError, e.Message);
            }

            PostProcess(item, s);
            Finish(item, s);
        }

        if (s.Mode == ArchiveMode.Extract && s.RecursiveExtract && extractedForRecursion.Count > 0 &&
            batch.Depth < MaxRecursiveDepth && !_stopNow.IsCancellationRequested && !_stopAfterCurrent)
        {
            lock (_lock) _queue.AddFirst(new Batch(extractedForRecursion, TaskSource.Recursive, batch.Depth + 1, ArchiveMode.Extract));
        }
    }

    /// <summary>候选密码顺序：本次运行中成功过的 → 临时密码 → 文件名中的密码 → 密码本（使用次数多的在前）。</summary>
    private List<string> BuildCandidates(ArchiveItem item, AppSettings s)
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
        if (s.ReadPasswordFromFilename)
            AddRange(FilenamePasswords.Extract(ArchiveNaming.GetTitle(Path.GetFileName(item.FilePath))));
        AddRange(_passwords.GetOrdered());
        return result;
    }

    private void PostProcess(ArchiveItem item, AppSettings s)
    {
        var r = item.Result;
        try
        {
            if (s.Mode == ArchiveMode.Test)
            {
                if (r.IsSuccess && s.WritePasswordToFilenameOnTest && r.Password is not null)
                    item.Members = TouchAll(Renamer.WritePassword(item.Members, r.Password, s));
                return;
            }

            if (r.IsSuccess && s.AfterSuccessEnabled)
            {
                if (s.DeleteSourceOnSuccess)
                {
                    Step("删除源文件...");
                    foreach (var m in item.Members) FileOps.DeleteToRecycleBin(m);
                }
                if (s.MoveSourceOnSuccess && !string.IsNullOrWhiteSpace(s.MoveSourceOnSuccessPath))
                    item.Members = MoveMembers(item.Members, s.MoveSourceOnSuccessPath);
                if (s.WritePasswordOnSuccess && r.Password is not null)
                    item.Members = TouchAll(Renamer.WritePassword(item.Members, r.Password, s));
                if (s.InsertTextOnSuccess)
                    item.Members = TouchAll(Renamer.InsertText(item.Members, s.InsertTextOnSuccessText, s.InsertTextOnSuccessPosition));
            }
            else if (!r.IsSuccess && r.Kind != ResultKind.UserStopped && r.Kind != ResultKind.Skip && s.AfterFailureEnabled)
            {
                if (s.MoveSourceOnFailure && !string.IsNullOrWhiteSpace(s.MoveSourceOnFailurePath))
                    item.Members = MoveMembers(item.Members, s.MoveSourceOnFailurePath);
                if (s.InsertTextOnFailure)
                    item.Members = TouchAll(Renamer.InsertText(item.Members, s.InsertTextOnFailureText, s.InsertTextOnFailurePosition));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            item.Notes.Add("源文件后续处理失败：" + e.Message);
        }
    }

    private List<string> MoveMembers(IReadOnlyList<string> members, string target)
    {
        var moved = new List<string>();
        foreach (var m in members)
        {
            if (!File.Exists(m)) { moved.Add(m); continue; }
            var dest = FileOps.MoveInto(m, target);
            Touch(dest);
            moved.Add(dest);
        }
        return moved;
    }

    private List<string> TouchAll(List<string> paths)
    {
        foreach (var p in paths) Touch(p);
        return paths;
    }

    private void Finish(ArchiveItem item, AppSettings s)
    {
        item.FinishedAt = DateTime.Now;
        var r = item.Result;
        lock (_lock)
        {
            switch (r.State)
            {
                case ResultState.Success: _summary.Success++; break;
                case ResultState.Fail: _summary.Fail++; break;
                default: _summary.Skip++; break;
            }
            _summary.ByResult[r.Kind == ResultKind.Skip ? "跳过" : r.Text] =
                _summary.ByResult.GetValueOrDefault(r.Kind == ResultKind.Skip ? "跳过" : r.Text) + 1;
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

        try { _history.Add(HistoryRecord.From(item, s.Mode)); }
        catch (IOException) { }
        ItemFinished?.Invoke(item, s.Mode);
    }

    // ---------- IProgressSink ----------
    public void Step(string text) => StepChanged?.Invoke(text);
    public void PasswordProgress(int index, int total, string password) =>
        PasswordProgressChanged?.Invoke(index, total, password);
    public void ExtractProgress(int percent) => ExtractProgressChanged?.Invoke(percent);
}
