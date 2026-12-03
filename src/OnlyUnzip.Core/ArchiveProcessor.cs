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

    /// <summary>是否优先在进程内调用 7z.dll 试密码。测试时可关闭，用来对比两条路径。</summary>
    public static bool UseNativeLibrary { get; set; } = true;

    /// <summary>并行试密码的任务数。</summary>
    public static int Parallelism { get; set; } = Math.Clamp(Environment.ProcessorCount, 2, 8);

    /// <summary>zip 文件名编码总是自动识别；识别不出时交给 7-Zip 按系统默认处理。</summary>
    public static string ResolveCodePage(string file)
    {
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
    /// <param name="members">分卷压缩包的全部分卷，首卷在前；为空时只有这一个文件</param>
    public async Task<ArchiveResult> FindPasswordAsync(string file, IReadOnlyList<string> candidates, string codePage,
        CancellationToken ct, IReadOnlyList<string>? members = null)
    {
        // 优先在进程内用 7z.dll 试密码，快得多；不适合的文件返回 null，继续走下面的 7z.exe 流程
        if (UseNativeLibrary)
        {
            var native = await SevenZipNative.FindPasswordAsync(_client.ExePath, members ?? new[] { file }, candidates,
                SearchAsync, _sink, ct).ConfigureAwait(false);
            if (native is not null) return native;
        }

        _sink.Step("检查压缩包");
        var list = await _client.ListAsync(file, Constants.FakePassword, codePage, ct).ConfigureAwait(false);
        if (list.Result.Kind == ResultKind.WrongPassword)
        {
            _sink.Step("找密码");
            return await SearchAsync(candidates,
                (pw, token) => _client.TestByListAsync(file, pw, codePage, token), ct).ConfigureAwait(false);
        }
        if (!list.Result.IsSuccess) return list.Result;

        var encrypted = list.Entries.Where(e => !e.IsFolder && e.Encrypted == true).ToList();
        if (encrypted.Count == 0) return ArchiveResult.Success(Constants.FakePassword);

        var target = encrypted.OrderBy(e => e.Size ?? long.MaxValue).First();
        _sink.Step("找密码");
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

    /// <summary>
    /// 测试或解压一个文件。解压时先放入唯一的临时文件夹，成功后再按模式移出。
    /// Nested 是解出的文件里本身是压缩包的那些（已经是移动后的路径），供递归解压直接使用；
    /// 为 null 表示不知道（走了 7z.exe），需要扫描解压出的文件夹。
    /// </summary>
    public async Task<(ArchiveResult Result, string? MainPath, List<string> AllPaths, List<string>? Nested)> ProcessAsync(
        ArchiveItem item, IReadOnlyList<string> candidates, CancellationToken ct)
    {
        var none = new List<string>();
        var file = item.FilePath;
        if (!File.Exists(file)) return (ArchiveResult.Skip("文件不存在"), null, none, null);

        var codePage = ResolveCodePage(file);
        var found = await FindPasswordAsync(file, candidates, codePage, ct, item.Members).ConfigureAwait(false);
        if (!found.IsSuccess || _s.RunMode == ArchiveMode.Test) return (found, null, none, null);

        var password = found.Password ?? Constants.FakePassword;
        var targetDir = Path.GetDirectoryName(file)!;
        var temp = Path.Combine(targetDir, Constants.TempFolderPrefix + Guid.NewGuid().ToString("N")[..8]);

        _sink.Step("解压");
        _sink.ExtractProgress(0);
        var rules = _s.FilterEnabled ? _s.FilterRules : new List<string>();
        // 优先在进程内解压；不适合的格式交给 7z.exe
        var nestedInTemp = new List<string>();
        var extract = UseNativeLibrary
            ? await SevenZipNative.ExtractAsync(_client.ExePath, item.Members, password, temp, rules, codePage,
                _sink.ExtractProgress, ct, nestedInTemp).ConfigureAwait(false)
            : null;
        var knowsNested = extract is not null;
        extract ??= await _client.ExtractAsync(file, password, temp, rules, codePage,
            _sink.ExtractProgress, ct).ConfigureAwait(false);
        if (!extract.IsSuccess)
        {
            TryDelete(temp);
            return (extract, null, none, null);
        }

        try
        {
            if (!Directory.Exists(temp)) Directory.CreateDirectory(temp);
            _sink.Step("整理文件");
            var title = ArchiveNaming.GetTitle(Path.GetFileName(file));
            var nested = knowsNested ? new List<string>() : null;
            var main = ExtractLayout.Place(temp, targetDir, title, _s.Layout, nestedInTemp, nested);
            TryDelete(temp);
            _sink.ExtractProgress(100);
            return (ArchiveResult.Success(password), main, new List<string> { main }, nested);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 移动失败时保留临时文件夹，避免丢失已解压的内容
            return (ArchiveResult.Fail(ResultKind.UnknownError, $"整理文件失败：{e.Message}，已解压的内容保留在 {temp}"), null, none, null);
        }
    }

    private static void TryDelete(string path)
    {
        try { FileOps.DeletePath(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
