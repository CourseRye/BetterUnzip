namespace OnlyUnzip.Core;

/// <summary>处理过程中的进度回调。</summary>
public interface IProgressSink
{
    void Step(string text);
    void PasswordProgress(int index, int total, string password);
    void ExtractProgress(int percent);
}

/// <summary>单个压缩文件的测试与解压流程。</summary>
public sealed class ArchiveProcessor
{
    private readonly SevenZipClient _client;
    private readonly AppSettings _s;
    private readonly IProgressSink _sink;

    public ArchiveProcessor(SevenZipClient client, AppSettings settings, IProgressSink sink)
    {
        _client = client;
        _s = settings;
        _sink = sink;
    }

    /// <summary>并行试密码的进程数。</summary>
    public static int Parallelism { get; set; } = Math.Clamp(Environment.ProcessorCount, 2, 8);

    public string ResolveCodePage(string file)
    {
        var setting = _s.ZipCodePage?.Trim() ?? "auto";
        if (setting.Equals("system", StringComparison.OrdinalIgnoreCase) || setting.Length == 0) return string.Empty;
        if (!setting.Equals("auto", StringComparison.OrdinalIgnoreCase)) return setting;
        var looksZip = file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                       ArchiveSignature.Detect(file) == ArchiveSignature.Format.Zip;
        return looksZip ? ZipEncodingDetector.Detect(file) ?? string.Empty : string.Empty;
    }

    /// <summary>
    /// 找出正确密码。
    /// 1. 先用虚拟密码列出内容：失败且提示密码错误，说明文件名也加密了，之后用 l 命令只解密文件头来试密码，速度最快。
    /// 2. 能列出内容时，直接读每个文件的加密标记：都没加密就是无密码；有加密的，只拿最小的加密文件用 t 命令试。
    ///    旧版测试的是“最小的文件”，遇到加密与不加密混合的 zip 时，最小文件可能没加密，会误报为无密码。
    /// 3. 多个密码同时用多个 7-Zip 进程并行测试，结果仍按密码优先级取第一个正确的。
    /// </summary>
    public async Task<ArchiveResult> FindPasswordAsync(string file, IReadOnlyList<string> candidates, string codePage,
        CancellationToken ct)
    {
        _sink.Step("检查压缩文件...");
        var list = await _client.ListAsync(file, Constants.FakePassword, codePage, ct).ConfigureAwait(false);
        if (list.Result.Kind == ResultKind.WrongPassword)
        {
            _sink.Step("文件名已加密，测试密码中...");
            return await SearchAsync(candidates,
                (pw, token) => _client.TestByListAsync(file, pw, codePage, token), ct).ConfigureAwait(false);
        }
        if (!list.Result.IsSuccess) return list.Result;

        var encrypted = list.Entries.Where(e => !e.IsFolder && e.Encrypted == true).ToList();
        if (encrypted.Count == 0) return ArchiveResult.Success(Constants.FakePassword);

        var target = encrypted.OrderBy(e => e.Size ?? long.MaxValue).First();
        _sink.Step("测试密码中...");
        return await SearchAsync(candidates,
            (pw, token) => _client.TestAsync(file, pw, target.Path, codePage, token), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 并行测试密码。结果按候选顺序判定：排在最前面的、不是“密码错误”的结果就是最终结果，
    /// 所以并行不会改变密码优先级，只是更快。
    /// </summary>
    public async Task<ArchiveResult> SearchAsync(IReadOnlyList<string> candidates,
        Func<string, CancellationToken, Task<ArchiveResult>> probe, CancellationToken ct)
    {
        var n = candidates.Count;
        if (n == 0) return ArchiveResult.Fail(ResultKind.WrongPassword);
        var results = new ArchiveResult?[n];
        using var inner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new Dictionary<Task<ArchiveResult>, int>();
        int next = 0, frontier = 0, stopAt = n;
        _sink.PasswordProgress(1, n, candidates[0]);

        while (true)
        {
            while (!ct.IsCancellationRequested && running.Count < Parallelism && next < stopAt)
            {
                var index = next++;
                running[probe(candidates[index], inner.Token)] = index;
            }
            if (running.Count == 0) break;

            var done = await Task.WhenAny(running.Keys).ConfigureAwait(false);
            var i = running[done];
            running.Remove(done);
            ArchiveResult r;
            try { r = await done.ConfigureAwait(false); }
            catch (OperationCanceledException) { r = ArchiveResult.Fail(ResultKind.UserStopped); }
            if (inner.IsCancellationRequested && !ct.IsCancellationRequested) continue;
            results[i] = r;
            if (r.Kind != ResultKind.WrongPassword) stopAt = Math.Min(stopAt, i + 1);

            while (frontier < n && results[frontier]?.Kind == ResultKind.WrongPassword) frontier++;
            if (frontier < n) _sink.PasswordProgress(frontier + 1, n, candidates[frontier]);
            if (frontier < n && results[frontier] is { } final)
            {
                inner.Cancel();
                await DrainAsync(running.Keys).ConfigureAwait(false);
                return final.IsSuccess ? ArchiveResult.Success(candidates[frontier]) : final;
            }
        }
        if (ct.IsCancellationRequested) return ArchiveResult.Fail(ResultKind.UserStopped);
        return ArchiveResult.Fail(ResultKind.WrongPassword);
    }

    private static async Task DrainAsync(IEnumerable<Task<ArchiveResult>> tasks)
    {
        foreach (var t in tasks.ToList())
        {
            try { await t.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    public string GetTargetDir(string file) =>
        _s.OutputFolderEnabled && !string.IsNullOrWhiteSpace(_s.OutputFolder)
            ? _s.OutputFolder
            : Path.GetDirectoryName(file)!;

    /// <summary>测试或解压一个文件。解压时先放入唯一的临时文件夹，成功后再按模式移出。</summary>
    public async Task<(ArchiveResult Result, string? MainPath, List<string> AllPaths)> ProcessAsync(
        ArchiveItem item, IReadOnlyList<string> candidates, CancellationToken ct)
    {
        var none = new List<string>();
        var file = item.FilePath;
        if (!File.Exists(file)) return (ArchiveResult.Skip("文件不存在"), null, none);

        var codePage = ResolveCodePage(file);
        var found = await FindPasswordAsync(file, candidates, codePage, ct).ConfigureAwait(false);
        if (!found.IsSuccess || _s.Mode == ArchiveMode.Test) return (found, null, none);

        var password = found.Password ?? Constants.FakePassword;
        var targetDir = GetTargetDir(file);
        Directory.CreateDirectory(targetDir);
        var temp = Path.Combine(targetDir, Constants.TempFolderPrefix + Guid.NewGuid().ToString("N")[..8]);

        _sink.Step("解压中...");
        _sink.ExtractProgress(0);
        var rules = _s.FilterEnabled ? _s.FilterRules : new List<string>();
        var extract = await _client.ExtractAsync(file, password, temp, _s.CoverMode, rules, codePage,
            _sink.ExtractProgress, ct).ConfigureAwait(false);
        if (!extract.IsSuccess)
        {
            TryDelete(temp);
            return (extract, null, none);
        }

        try
        {
            if (!Directory.Exists(temp)) Directory.CreateDirectory(temp);
            _sink.Step("解压完成，移出临时文件夹中...");
            var title = ArchiveNaming.GetTitle(Path.GetFileName(file));
            var (main, all) = ExtractLayout.Place(temp, targetDir, title, _s.ExtractMode);
            if (_s.BreakFolderEnabled)
            {
                _sink.Step("解散文件夹中...");
                for (var i = 0; i < all.Count; i++)
                {
                    // 只处理本次新建或移出的文件夹，绝不处理用户原有的目标文件夹
                    if (!Directory.Exists(all[i]) || FileOps.PathEquals(all[i], targetDir)) continue;
                    var broken = ExtractLayout.BreakFolder(all[i], _s.BreakFolderMode);
                    if (FileOps.PathEquals(main, all[i])) main = broken;
                    all[i] = broken;
                }
            }
            TryDelete(temp);
            _sink.ExtractProgress(100);
            return (ArchiveResult.Success(password), main, all);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 移动失败时保留临时文件夹，避免丢失已解压的内容
            return (ArchiveResult.Fail(ResultKind.UnknownError, $"移动解压结果失败：{e.Message}，内容保留在 {temp}"), null, none);
        }
    }

    private static void TryDelete(string path)
    {
        try { FileOps.DeletePath(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
