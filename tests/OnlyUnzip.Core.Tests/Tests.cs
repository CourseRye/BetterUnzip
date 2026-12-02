using System.Text;
using OnlyUnzip.Core;

public sealed class Tests
{
    private readonly string _sevenZip;
    private readonly SevenZipClient _client;
    private readonly string _repo;
    private string _work = "";

    public Tests(string sevenZip)
    {
        _sevenZip = sevenZip;
        _client = new SevenZipClient(sevenZip);
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "test-assets"))) dir = Path.GetDirectoryName(dir);
        _repo = dir ?? throw new InvalidOperationException("找不到仓库根目录");
    }

    private string Assets => Path.Combine(_repo, "test-assets");
    private string Fixtures => Path.Combine(_repo, "tests", "OnlyUnzip.Core.Tests", "fixtures");

    public void ResetWorkDir()
    {
        _work = Path.Combine(Path.GetTempPath(), "ouz-tests", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_work);
    }

    // ---------- 断言与工具 ----------

    private static void Eq<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what} 期望 [{expected}]，实际 [{actual}]");
    }

    private static void True(bool cond, string what)
    {
        if (!cond) throw new Exception(what);
    }

    private string CopyAsset(string name, string? subDir = null)
    {
        var dir = subDir is null ? _work : Path.Combine(_work, subDir);
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, name);
        File.Copy(Path.Combine(Assets, name), dest);
        return dest;
    }

    private string WriteFile(string relative, string content)
    {
        var path = Path.Combine(_work, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>用 7-Zip 生成测试压缩包。</summary>
    private async Task<string> MakeArchive(string archive, IEnumerable<string> inputs, string? password = null,
        bool encryptHeaders = false, string? volumeSize = null, string? type = null, int? level = null, params string[] extra)
    {
        var args = new List<string> { "a", "-y" };
        args.AddRange(extra);
        if (level is not null) args.Add("-mx" + level);
        if (type is not null) args.Add("-t" + type);
        if (encryptHeaders) args.Add("-mhe=on");
        if (volumeSize is not null) args.Add("-v" + volumeSize);
        args.Add("--");
        args.Add(archive);
        args.AddRange(inputs);
        var run = await _client.RunAsync(args, password, null, CancellationToken.None);
        Eq(0, run.ExitCode, "创建压缩包 " + run.All);
        return archive;
    }

    private sealed class Sink : IProgressSink
    {
        public int MaxPasswordIndex;
        public void Step(string text) { }
        public void PasswordProgress(int index, int total, string password) => MaxPasswordIndex = Math.Max(MaxPasswordIndex, index);
        public void ExtractProgress(int percent) { }
    }

    private sealed record Env(SettingsStore Settings, PasswordStore Passwords, HistoryStore History, TaskEngine Engine);

    private Env MakeEnv(Action<AppSettings>? configure = null)
    {
        var data = Path.Combine(_work, "_data");
        var settings = new SettingsStore(Path.Combine(data, "settings.json"));
        settings.Update(s => configure?.Invoke(s));
        var passwords = new PasswordStore(Path.Combine(data, "passwords.json"), Path.Combine(data, "backup"));
        var history = new HistoryStore(Path.Combine(data, "history"));
        var engine = new TaskEngine(settings, passwords, history, _ => _sevenZip);
        return new Env(settings, passwords, history, engine);
    }

    private static async Task<(RunSummary Summary, List<ArchiveItem> Items)> Run(Env env, params string[] paths)
    {
        var items = new List<ArchiveItem>();
        var done = new TaskCompletionSource<RunSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnItem(ArchiveItem i, ArchiveMode _) { lock (items) items.Add(i); }
        void OnFinish(RunSummary s) => done.TrySetResult(s);
        void OnError(Exception e) => done.TrySetException(e);
        env.Engine.ItemFinished += OnItem;
        env.Engine.RunFinished += OnFinish;
        env.Engine.Error += OnError;
        env.Engine.Enqueue(paths);
        var finished = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromMinutes(2)));
        env.Engine.ItemFinished -= OnItem;
        env.Engine.RunFinished -= OnFinish;
        env.Engine.Error -= OnError;
        if (finished != done.Task) throw new TimeoutException("任务超时");
        return (await done.Task, items);
    }

    private string Out(string name) => Path.Combine(_work, name);

    // ---------- 文件名规则 ----------

    public void T_Naming_Volumes()
    {
        Eq("a.7z.001", ArchiveNaming.GuessFirstVolume("a.7z.003"));
        Eq("a.part01.rar", ArchiveNaming.GuessFirstVolume("a.part07.rar"));
        Eq("a.zip", ArchiveNaming.GuessFirstVolume("a.z02"));
        Eq<string?>(null, ArchiveNaming.GuessFirstVolume("a.7z"));
        Eq("a", ArchiveNaming.GetTitle("a.7z"));
        Eq("a", ArchiveNaming.GetTitle("a.part1.rar"));
        Eq("a", ArchiveNaming.GetTitle("a.tar.gz"));
        Eq("a.b", ArchiveNaming.GetTitle("a.b.zip"));
        True(ArchiveNaming.IsExcluded("x.docx"), "docx 应被排除");
    }

    public void T_PasswordImport_TrimsAndKeepsRaw()
    {
        var list = PasswordImport.ParseText("abc\r\n  def  \n\n");
        True(list.Contains("abc") && list.Contains("  def  ") && list.Contains("def"), string.Join("|", list));
        True(!list.Any(p => p.Contains('\n') || p.Contains('\r')), "不应包含换行");
        var file = WriteFile("pw.txt", "p1\r\np2\r\n");
        var fromFile = PasswordImport.ReadFromFiles(new[] { file });
        Eq("p1,p2", string.Join(",", fromFile));
    }

    // ---------- 旧版密码本 ----------

    public void T_Pickle_AllProtocols()
    {
        foreach (var p in new[] { 2, 3, 4, 5 })
        {
            True(LegacyPickleReader.TryReadPasswords(Path.Combine(Fixtures, "legacy", $"password_p{p}.pkl"), out var entries), $"协议 {p} 读取失败");
            Eq(3, entries.Count, $"协议 {p} 数量");
            var e = entries.Single(x => x.Password == "123");
            Eq(5, e.UseCount, "使用次数");
            True(entries.Any(x => x.Password == "密码 带空格"), "中文密码");
            True(entries.Any(x => x.Password == "a\"b%PATH%&^"), "特殊字符密码");
        }
        True(LegacyPickleReader.TryReadPasswords(Path.Combine(Fixtures, "legacy", "password_old_dict.pkl"), out var old), "旧字典格式");
        Eq(2, old.Count);
    }

    public void T_Pickle_MaliciousIsNotExecuted()
    {
        var marker = "/tmp/onlyunzip_pwned";
        if (File.Exists(marker)) File.Delete(marker);
        LegacyPickleReader.TryReadPasswords(Path.Combine(Fixtures, "legacy", "evil.pkl"), out var entries);
        Eq(0, entries.Count);
        True(!File.Exists(marker), "恶意 pickle 不应执行代码");
        // 作为普通文件拖入密码页时也不会执行
        PasswordImport.ReadFromFiles(new[] { Path.Combine(Fixtures, "legacy", "evil.pkl") });
        True(!File.Exists(marker), "导入时也不应执行代码");
    }

    // ---------- zip 编码 ----------

    public void T_ZipEncoding()
    {
        string? D(string n) => ZipEncodingDetector.Detect(Path.Combine(Fixtures, "zipenc", n));
        Eq("936", D("gbk.zip"), "GBK");
        Eq("932", D("sjis.zip"), "Shift-JIS");
        Eq("65001", D("utf8noflag.zip"), "无标志 UTF-8");
        Eq<string?>(null, D("utf8flag.zip"), "有标志 UTF-8");
        Eq<string?>(null, D("ascii.zip"), "纯英文");
    }

    public async Task T_ZipEncoding_ExtractsCorrectNames()
    {
        // Linux 版 7-Zip 不支持非 UTF-8 代码页，会写出无法读取的原始字节文件名，此项只在 Windows 上验证
        if (!OperatingSystem.IsWindows()) return;
        var env = MakeEnv(s => { s.RunMode = ArchiveMode.Extract; });
        var src = Path.Combine(_work, "sjis.zip");
        File.Copy(Path.Combine(Fixtures, "zipenc", "sjis.zip"), src);
        var (summary, items) = await Run(env, src);
        Eq(1, summary.Success, items.FirstOrDefault()?.Result.Text + items.FirstOrDefault()?.Result.Detail);
        True(File.Exists(Out("sjis/テスト画像です.txt")), "日文文件名应正确");
        True(File.Exists(Out("sjis/フォルダ/ファイル名.jpg")), "日文路径应正确");
    }

    // ---------- 密码查找 ----------

    public async Task T_Search_PreservesPriorityUnderParallelism()
    {
        var p = new ArchiveProcessor(_client, new AppSettings(), new Sink());
        var candidates = Enumerable.Range(0, 30).Select(i => "pw" + i).ToList();
        // 第 12 个和第 5 个都“正确”，第 12 个先返回，结果仍应是排在前面的第 5 个
        var result = await p.SearchAsync(candidates, async (pw, ct) =>
        {
            var i = int.Parse(pw[2..]);
            await Task.Delay(i == 5 ? 300 : 10, ct);
            return i is 5 or 12 ? ArchiveResult.Success(pw) : ArchiveResult.Fail(ResultKind.WrongPassword);
        }, CancellationToken.None);
        Eq("pw5", result.Password);
    }

    public async Task T_Search_StopsOnFatalError()
    {
        var p = new ArchiveProcessor(_client, new AppSettings(), new Sink());
        var calls = 0;
        var result = await p.SearchAsync(Enumerable.Range(0, 100).Select(i => "pw" + i).ToList(), async (pw, ct) =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(5, ct);
            return pw == "pw3" ? ArchiveResult.Fail(ResultKind.MissingVolume) : ArchiveResult.Fail(ResultKind.WrongPassword);
        }, CancellationToken.None);
        Eq(ResultKind.MissingVolume, result.Kind);
        True(calls < 30, $"遇到致命错误后应停止，实际调用 {calls} 次");
    }

    public async Task T_Search_Cancel()
    {
        var p = new ArchiveProcessor(_client, new AppSettings(), new Sink());
        using var cts = new CancellationTokenSource(200);
        var result = await p.SearchAsync(Enumerable.Range(0, 100).Select(i => "pw" + i).ToList(), async (pw, ct) =>
        {
            try { await Task.Delay(50, ct); }
            catch (OperationCanceledException) { return ArchiveResult.Fail(ResultKind.UserStopped); }
            return ArchiveResult.Fail(ResultKind.WrongPassword);
        }, cts.Token);
        Eq(ResultKind.UserStopped, result.Kind);
    }

    public async Task T_Test_PasswordFromBook()
    {
        var file = CopyAsset("解压密码123 从文件名中读取密码.7z");
        var env = MakeEnv(s => s.RunMode = ArchiveMode.Test);
        env.Passwords.Add(new[] { "x", "123" });
        var (summary, items) = await Run(env, file);
        Eq(1, summary.Success, "成功数");
        Eq("123", items[0].Result.Password);
        Eq(1, env.Passwords.GetEntries().Single(e => e.Password == "123").UseCount, "使用次数应加一");
    }

    public async Task T_Test_WrongPasswordWithoutSource()
    {
        var file = CopyAsset("解压密码123 从文件名中读取密码.7z");
        var env = MakeEnv(s => s.RunMode = ArchiveMode.Test);
        env.Passwords.Add(new[] { "x1", "x2", "x3" });
        var (_, items) = await Run(env, file);
        Eq(ResultKind.WrongPassword, items[0].Result.Kind);
    }

    public async Task T_Test_EncryptedHeadersManyPasswords()
    {
        var src = WriteFile("src/data.txt", new string('a', 5000));
        var archive = await MakeArchive(Out("he.7z"), new[] { src }, "right pw", encryptHeaders: true);
        var env = MakeEnv(s => s.RunMode = ArchiveMode.Test);
        env.Passwords.Add(Enumerable.Range(0, 40).Select(i => "wrong" + i).Append("right pw"));
        var (_, items) = await Run(env, archive);
        Eq("right pw", items[0].Result.Password);
    }

    public async Task T_Test_MixedEncryptionZipIsNotReportedAsNoPassword()
    {
        // 旧版只测最小的文件：最小文件没加密时会误报为“无密码”
        var plain = WriteFile("src/tiny.txt", "1");
        var secret = WriteFile("src/secret.txt", new string('s', 3000));
        var archive = Out("mixed.zip");
        await MakeArchive(archive, new[] { plain }, type: "zip");
        await MakeArchive(archive, new[] { secret }, password: "zipPW", type: "zip");
        var env = MakeEnv(s => s.RunMode = ArchiveMode.Test);
        env.Passwords.Add(new[] { "nope", "zipPW" });
        var (_, items) = await Run(env, archive);
        Eq("zipPW", items[0].Result.Password);
    }

    public async Task T_Test_NoPassword()
    {
        var file = CopyAsset("测试模式 将密码写入文件名（无密码）.zip");
        var env = MakeEnv(s => s.RunMode = ArchiveMode.Test);
        var (_, items) = await Run(env, file);
        True(items[0].Result.IsSuccess, items[0].Result.Text);
        Eq("", items[0].Result.PasswordText, "无密码时不显示密码");
    }

    public async Task T_SpecialCharacterPassword()
    {
        var pw = "a\"b c%PATH%&^|<>";
        var src = WriteFile("src/x.txt", "hello");
        var archive = await MakeArchive(Out("special.7z"), new[] { src }, pw, encryptHeaders: true);
        var env = MakeEnv(s => s.RunMode = ArchiveMode.Extract);
        env.Passwords.Add(new[] { "other", pw });
        var (_, items) = await Run(env, archive);
        Eq(pw, items[0].Result.Password, items[0].Result.Text + items[0].Result.Detail);
        True(File.Exists(Out("special/x.txt")), "应解压到同名文件夹");
    }

    public async Task T_FileNameWithShellCharacters()
    {
        var src = WriteFile("src/x.txt", "hello");
        var archive = await MakeArchive(Out("100%PATH% & ^ (1).7z"), new[] { src });
        var env = MakeEnv(s => { s.RunMode = ArchiveMode.Extract; });
        var (_, items) = await Run(env, archive);
        True(items[0].Result.IsSuccess, items[0].Result.Text + items[0].Result.Detail);
        True(File.Exists(Out("100%PATH% & ^ (1)/x.txt")), "同名文件夹应保留原名");
    }

    // ---------- 进程内试密码（7z.dll） ----------

    /// <summary>生成几种常见的加密压缩包，正确密码排在候选的最后。</summary>
    private async Task<List<(string Name, string Path, string? Password)>> MakeEncryptedSet()
    {
        var small = WriteFile("src/small.txt", "small");
        var big = WriteFile("src/big.txt", new string('b', 200_000));
        var set = new List<(string, string, string?)>
        {
            ("7z 文件名加密", await MakeArchive(Out("he.7z"), new[] { small, big }, "pw 7z", encryptHeaders: true), "pw 7z"),
            ("7z 文件名不加密", await MakeArchive(Out("plain.7z"), new[] { small, big }, "pw7"), "pw7"),
            ("zip ZipCrypto", await MakeArchive(Out("zc.zip"), new[] { small, big }, "zcPW", type: "zip"), "zcPW"),
            ("zip AES-256", await MakeArchive(Out("aes.zip"), new[] { small, big }, "aesPW", type: "zip", extra: new[] { "-mem=AES256" }), "aesPW"),
            ("zip 无密码", await MakeArchive(Out("none.zip"), new[] { small }, type: "zip"), null),
        };
        var mixed = Out("mixed.zip");
        await MakeArchive(mixed, new[] { small }, type: "zip");
        await MakeArchive(mixed, new[] { big }, password: "mixPW", type: "zip");
        set.Add(("zip 部分加密", mixed, "mixPW"));
        return set;
    }

    private async Task<ArchiveResult> Find(string file, IReadOnlyList<string> candidates, bool native)
    {
        var old = ArchiveProcessor.UseNativeLibrary;
        ArchiveProcessor.UseNativeLibrary = native;
        try
        {
            var p = new ArchiveProcessor(_client, new AppSettings(), new Sink());
            return await p.FindPasswordAsync(file, candidates, ArchiveProcessor.ResolveCodePage(file), CancellationToken.None);
        }
        finally { ArchiveProcessor.UseNativeLibrary = old; }
    }

    public async Task T_Native_MatchesProcess()
    {
        var candidates = Enumerable.Range(0, 20).Select(i => "wrong" + i).ToList();
        foreach (var (name, path, password) in await MakeEncryptedSet())
        {
            var list = password is null ? candidates : candidates.Append(password).ToList();
            var viaExe = await Find(path, list, native: false);
            var viaDll = await Find(path, list, native: true);
            Eq(viaExe.Kind, viaDll.Kind, name + " 结果");
            Eq(viaExe.Password, viaDll.Password, name + " 密码");
            Eq(password ?? Constants.FakePassword, viaDll.Password, name + " 应找到正确密码");
            var wrong = await Find(path, candidates, native: true);
            if (password is not null) Eq(ResultKind.WrongPassword, wrong.Kind, name + " 没有正确密码时");
        }
    }

    public async Task T_Native_IsActuallyUsed()
    {
        // 只在 Windows 上有 7z.dll；其他系统会退回 7z.exe，这里跳过
        if (!OperatingSystem.IsWindows()) return;
        var set = await MakeEncryptedSet();
        foreach (var (name, path, password) in set)
        {
            var r = await SevenZipNative.FindPasswordAsync(_sevenZip, path, new[] { "x", password ?? "y" },
                new ArchiveProcessor(_client, new AppSettings(), new Sink()).SearchAsync, new Sink(), CancellationToken.None);
            True(r is not null, name + " 应在进程内处理，而不是退回 7z.exe");
        }
    }

    public async Task T_Native_Cancel()
    {
        if (!OperatingSystem.IsWindows()) return;
        var set = await MakeEncryptedSet();
        var he = set.First(x => x.Name == "7z 文件名加密").Path;
        using var cts = new CancellationTokenSource(300);
        var p = new ArchiveProcessor(_client, new AppSettings(), new Sink());
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await p.FindPasswordAsync(he, Enumerable.Range(0, 5000).Select(i => "w" + i).ToList(), "", cts.Token);
        Eq(ResultKind.UserStopped, r.Kind);
        True(sw.ElapsedMilliseconds < 10_000, $"停止应很快生效，实际 {sw.ElapsedMilliseconds} ms");
    }

    /// <summary>对比两条路径的耗时，结果打印在测试输出里。</summary>
    public async Task T_Perf_NativeVsProcess()
    {
        var set = await MakeEncryptedSet();
        foreach (var (name, path, password) in set.Where(x => x.Password is not null))
        {
            // 7z 的密钥派生本身就慢，用少一些的密码，避免测试太久
            var count = name.StartsWith("7z") ? 100 : 1000;
            var list = Enumerable.Range(0, count).Select(i => "wrong" + i).Append(password!).ToList();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var viaExe = await Find(path, list, native: false);
            var exeMs = sw.ElapsedMilliseconds;
            sw.Restart();
            var viaDll = await Find(path, list, native: true);
            var dllMs = sw.ElapsedMilliseconds;
            Eq(password, viaExe.Password, name);
            Eq(password, viaDll.Password, name);
            Console.WriteLine($"PERF {name}，{count + 1} 个密码：7z.exe {exeMs} ms，7z.dll {dllMs} ms，" +
                              $"快 {(dllMs == 0 ? exeMs : exeMs / (double)dllMs):0.0} 倍");
        }
    }

    // ---------- 7z 密钥缓存 ----------

    private static List<string> Wrong(string prefix, int n) =>
        Enumerable.Range(0, n).Select(i => $"{prefix}-{Guid.NewGuid():N}-{i}").ToList();

    public async Task T_7zKey_FilterNeverDropsRightPassword()
    {
        var small = WriteFile("src/small.txt", "small");
        var big = WriteFile("src/big.txt", new string('b', 200_000));
        var cases = new (string Name, string Path, string Password)[]
        {
            ("文件名加密 LZMA2", await MakeArchive(Out("k1.7z"), new[] { small, big }, "kpw1", encryptHeaders: true), "kpw1"),
            ("文件名不加密 LZMA2", await MakeArchive(Out("k2.7z"), new[] { small, big }, "kpw2"), "kpw2"),
            ("文件名不加密 LZMA", await MakeArchive(Out("k3.7z"), new[] { small, big }, "密码 3", extra: new[] { "-m0=LZMA" }), "密码 3"),
            ("头部不压缩", await MakeArchive(Out("k4.7z"), new[] { small, big }, "kpw4", extra: new[] { "-mhc=off" }), "kpw4"),
            ("文件名加密 LZMA", await MakeArchive(Out("k5.7z"), new[] { small, big }, "kpw5", encryptHeaders: true, extra: new[] { "-m0=LZMA" }), "kpw5"),
            ("单个文件文件名加密", await MakeArchive(Out("k6.7z"), new[] { small }, "kpw6", encryptHeaders: true), "kpw6"),
            ("单个大文件文件名加密", await MakeArchive(Out("k7.7z"), new[] { big }, "kpw7", encryptHeaders: true), "kpw7"),
        };
        foreach (var (name, path, password) in cases)
        {
            using var s = File.OpenRead(path);
            var probe = SevenZipKeyProbe.TryRead(s);
            True(probe is not null, name + " 应能读出加密参数：" + SevenZipKeyProbe.LastFailure);
            True(probe!.MayMatch(SevenZipKeyCache.Derive(password, probe.Cycles, probe.Salt)), name + " 正确密码必须通过预检");
            var passed = Wrong("w", 300).Count(w => probe.MayMatch(SevenZipKeyCache.Derive(w, probe.Cycles, probe.Salt)));
            Console.WriteLine($"INFO {name}：300 个错误密码有 {passed} 个通过预检");
            True(passed <= 12, $"{name} 预检应排除绝大多数错误密码，实际通过 {passed} 个");
        }
        using (var plain = File.OpenRead(await MakeArchive(Out("none.7z"), new[] { small })))
            True(SevenZipKeyProbe.TryRead(plain) is null, "没加密的 7z 不需要预检");
    }

    public async Task T_7zKey_CacheMakesRepeatFast()
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = WriteFile("src/c.txt", new string('c', 50_000));
        var he = await MakeArchive(Out("cache-he.7z"), new[] { file }, "cachePW", encryptHeaders: true);
        var plain = await MakeArchive(Out("cache-plain.7z"), new[] { file }, "cachePW");
        var list = Wrong("cache", 300).Append("cachePW").ToList();
        foreach (var path in new[] { he, plain })
        {
            using (var fs = File.OpenRead(path))
            {
                var probe = SevenZipKeyProbe.TryRead(fs);
                Console.WriteLine($"INFO {Path.GetFileName(path)} 预检参数：{(probe is null ? "读不出，" + SevenZipKeyProbe.LastFailure : $"轮数 {probe.Cycles}，盐 {probe.Salt.Length} 字节")}");
                if (probe is not null)
                {
                    var t0 = System.Diagnostics.Stopwatch.StartNew();
                    var keys = Wrong("d", 8).Select(w => SevenZipKeyCache.Derive(w, probe.Cycles, probe.Salt)).ToList();
                    Console.WriteLine($"INFO 单线程算一个密钥 {t0.ElapsedMilliseconds / 8.0:0.0} ms；通过预检 {keys.Count(probe.MayMatch)} / 8");
                }
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var first = await Find(path, list, native: true);
            var firstMs = sw.ElapsedMilliseconds;
            sw.Restart();
            var again = await Find(path, list, native: true);
            var againMs = sw.ElapsedMilliseconds;
            Eq("cachePW", first.Password, "第一次");
            Eq("cachePW", again.Password, "第二次");
            Console.WriteLine($"PERF 7z {Path.GetFileName(path)}，301 个密码：首次 {firstMs} ms，密钥已缓存 {againMs} ms，" +
                              $"快 {(againMs == 0 ? firstMs : firstMs / (double)againMs):0.0} 倍");
            True(againMs * 5 < firstMs || againMs < 300, $"缓存后应明显更快：首次 {firstMs} ms，再次 {againMs} ms");
        }
        // 换一个同样设置的新压缩包，同一批密码仍然命中缓存
        var other = await MakeArchive(Out("cache-other.7z"), new[] { file }, "cachePW", encryptHeaders: true);
        var t = System.Diagnostics.Stopwatch.StartNew();
        Eq("cachePW", (await Find(other, list, native: true)).Password, "另一个压缩包");
        Console.WriteLine($"PERF 7z 另一个压缩包用同一批密码：{t.ElapsedMilliseconds} ms");
    }

    // ---------- 分卷与解压走 7z.dll ----------

    public async Task T_Native_Volumes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var big = WriteFile("src/vol.bin", "");
        var bytes = new byte[400_000];
        new Random(3).NextBytes(bytes);
        File.WriteAllBytes(big, bytes);
        var sets = new List<(string Name, string[] Files, string Password)>();
        await MakeArchive(Out("v7.7z"), new[] { big }, "v7pw", volumeSize: "100k");
        sets.Add(("7z 分卷", Directory.GetFiles(_work, "v7.7z.*").OrderBy(f => f).ToArray(), "v7pw"));
        await MakeArchive(Out("v7he.7z"), new[] { big }, "v7he", encryptHeaders: true, volumeSize: "100k");
        sets.Add(("7z 分卷文件名加密", Directory.GetFiles(_work, "v7he.7z.*").OrderBy(f => f).ToArray(), "v7he"));
        await MakeArchive(Out("vz.zip"), new[] { big }, "vzpw", type: "zip", volumeSize: "100k", extra: new[] { "-mem=AES256" });
        sets.Add(("zip 分卷", Directory.GetFiles(_work, "vz.zip.*").OrderBy(f => f).ToArray(), "vzpw"));
        var candidates = Wrong("v", 200);
        foreach (var (name, files, password) in sets)
        {
            True(files.Length >= 3, name + " 应有多个分卷");
            var list = candidates.Append(password).ToList();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await SevenZipNative.FindPasswordAsync(_sevenZip, files, list,
                new ArchiveProcessor(_client, new AppSettings(), new Sink()).SearchAsync, new Sink(), CancellationToken.None);
            var dllMs = sw.ElapsedMilliseconds;
            True(r is not null, name + " 应在进程内处理");
            Eq(password, r!.Password, name + " 密码");
            sw.Restart();
            var viaExe = await Find(files[0], list, native: false);
            var exeMs = sw.ElapsedMilliseconds;
            Eq(password, viaExe.Password, name + " 7z.exe 结果");
            Console.WriteLine($"PERF {name}，201 个密码：7z.exe {exeMs} ms，7z.dll {dllMs} ms，快 {(dllMs == 0 ? exeMs : exeMs / (double)dllMs):0.0} 倍");

            var outDir = Out("x-" + name);
            var ex = await SevenZipNative.ExtractAsync(_sevenZip, files, password, outDir, Array.Empty<string>(), null, null, CancellationToken.None);
            True(ex is { IsSuccess: true }, name + " 应在进程内解压成功：" + ex?.Kind + ex?.Detail);
            True(File.ReadAllBytes(Path.Combine(outDir, "vol.bin")).AsSpan().SequenceEqual(bytes), name + " 解出的内容应一致");
        }
    }

    /// <summary>同一个压缩包，7z.dll 和 7z.exe 解出的文件应完全一样。</summary>
    public async Task T_Native_ExtractMatchesExe()
    {
        if (!OperatingSystem.IsWindows()) return;
        WriteFile("tree/a.txt", "a");
        WriteFile("tree/子目录/中文 文件.txt", "中文内容");
        WriteFile("tree/子目录/深/b.url", "[InternetShortcut]");
        WriteFile("tree/子目录/深/c.bin", new string('x', 300_000));
        Directory.CreateDirectory(Out("tree/空目录"));
        File.SetLastWriteTimeUtc(Out("tree/a.txt"), new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        File.SetAttributes(Out("tree/子目录/中文 文件.txt"), FileAttributes.ReadOnly);
        var tree = Out("tree");
        var cases = new (string Name, string Path, string Password, string[] Rules)[]
        {
            ("7z 文件名加密", await MakeArchive(Out("e1.7z"), new[] { tree }, "e1", encryptHeaders: true), "e1", Array.Empty<string>()),
            ("zip AES", await MakeArchive(Out("e2.zip"), new[] { tree }, "e2", type: "zip", extra: new[] { "-mem=AES256" }), "e2", Array.Empty<string>()),
            ("zip 无密码 + 过滤", await MakeArchive(Out("e3.zip"), new[] { tree }, type: "zip"), Constants.FakePassword, new[] { "*.url", "深" }),
            ("7z 过滤", await MakeArchive(Out("e4.7z"), new[] { tree }, "e4"), "e4", new[] { "*.URL" }),
        };
        foreach (var (name, path, password, rules) in cases)
        {
            var viaDll = Out("dll-" + name);
            var viaExe = Out("exe-" + name);
            var r1 = await SevenZipNative.ExtractAsync(_sevenZip, new[] { path }, password, viaDll, rules, null, null, CancellationToken.None);
            var r2 = await _client.ExtractAsync(path, password, viaExe, rules, null, null, CancellationToken.None);
            True(r1 is { IsSuccess: true }, name + " 7z.dll：" + r1?.Kind + r1?.Detail);
            True(r2.IsSuccess, name + " 7z.exe：" + r2.Kind + r2.Detail);
            Eq(Listing(viaExe), Listing(viaDll), name + " 文件和内容");
            Eq(TimesAndAttributes(viaExe), TimesAndAttributes(viaDll), name + " 修改时间和属性");
        }

        // 错误密码：报告为密码错误
        var bad = await SevenZipNative.ExtractAsync(_sevenZip, new[] { cases[1].Path }, "wrong", Out("bad"), Array.Empty<string>(), null, null, CancellationToken.None);
        Eq(ResultKind.WrongPassword, bad?.Kind, "错误密码");
    }

    private static string TimesAndAttributes(string root)
    {
        if (!Directory.Exists(root)) return "(无)";
        var lines = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/') + " " + File.GetLastWriteTimeUtc(p).ToString("o") +
                         ((File.GetAttributes(p) & FileAttributes.ReadOnly) != 0 ? " 只读" : ""))
            .OrderBy(l => l, StringComparer.Ordinal);
        return string.Join("\n", lines);
    }

    /// <summary>解压时顺便认出的压缩包，必须和解压后逐个文件检查的结果完全一样。</summary>
    public async Task T_Native_NestedArchivesMatchScan()
    {
        if (!OperatingSystem.IsWindows()) return;
        WriteFile("n/src/x.txt", "x");
        Directory.CreateDirectory(Out("n/tree/sub"));
        await MakeArchive(Out("n/tree/a.zip"), new[] { Out("n/src/x.txt") }, type: "zip");
        await MakeArchive(Out("n/tree/sub/b.7z"), new[] { Out("n/src/x.txt") });
        File.Move(Out("n/tree/sub/b.7z"), Out("n/tree/sub/改过名.abc"));
        await MakeArchive(Out("n/tree/sub/doc.zip"), new[] { Out("n/src/x.txt") }, type: "zip");
        File.Move(Out("n/tree/sub/doc.zip"), Out("n/tree/sub/doc.docx"));
        await MakeArchive(Out("n/tree/v.7z"), new[] { Out("n/src/x.txt") }, volumeSize: "1k");
        WriteFile("n/tree/plain.txt", "plain");
        WriteFile("n/tree/empty.bin", "");
        var outer = await MakeArchive(Out("n/outer.7z"), new[] { Out("n/tree") });

        foreach (var layout in new[] { ExtractLayoutMode.Tidy, ExtractLayoutMode.Flatten })
        {
            var temp = Out("n/temp-" + layout);
            var nested = new List<string>();
            var r = await SevenZipNative.ExtractAsync(_sevenZip, new[] { outer }, Constants.FakePassword, temp,
                Array.Empty<string>(), null, null, CancellationToken.None, nested);
            True(r is { IsSuccess: true }, "解压：" + r?.Kind + r?.Detail);
            var moved = new List<string>();
            var dest = ExtractLayout.Place(temp, Out("n/final-" + layout), "outer", layout, nested, moved);
            var scanned = Directory.GetFiles(dest, "*", SearchOption.AllDirectories).Where(FileCollector.IsArchive)
                .Select(p => Path.GetRelativePath(dest, p)).OrderBy(p => p, StringComparer.Ordinal).ToList();
            var found = moved.Select(p => Path.GetRelativePath(dest, p)).OrderBy(p => p, StringComparer.Ordinal).ToList();
            Eq(string.Join(" | ", scanned), string.Join(" | ", found), layout + " 认出的压缩包");
            True(found.Any(f => f.EndsWith("改过名.abc")) && !found.Any(f => f.EndsWith(".docx")), string.Join(" | ", found));
            True(found.All(File.Exists), "移动后的路径应存在");
        }
    }

    public void T_DictionarySizeAndParallelism()
    {
        Eq<long?>(1L << 24, SevenZipNative.ParseDictionarySize("LZMA2:24 7zAES:19"));
        Eq<long?>(1L << 26, SevenZipNative.ParseDictionarySize("BCJ2 LZMA:26 LZMA:20:lc0:lp2"));
        Eq<long?>(1536L << 20, SevenZipNative.ParseDictionarySize("LZMA2:1536m 7zAES:19"));
        Eq<long?>(32L << 20, SevenZipNative.ParseDictionarySize("v5:32m:m3"));
        Eq<long?>(1L << 24, SevenZipNative.ParseDictionarySize("PPMD:o6:mem24"));
        Eq<long?>(null, SevenZipNative.ParseDictionarySize("Deflate"));
        Eq<long?>(null, SevenZipNative.ParseDictionarySize("AES-256 Deflate"));
        Eq(int.MaxValue, SevenZipNative.MemoryLimitedParallelism(null));
        True(SevenZipNative.MemoryLimitedParallelism(1L << 30) <= 1, "1 GB 字典只能一个一个试");
        True(SevenZipNative.MemoryLimitedParallelism(1L << 24) >= 8, "16 MB 字典不应限制");
    }

    private static string Listing(string root)
    {
        if (!Directory.Exists(root)) return "(无)";
        var lines = Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/') +
                         (File.Exists(p) ? " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)))[..12] : "/"))
            .OrderBy(l => l, StringComparer.Ordinal);
        return string.Join("\n", lines);
    }

    public void T_Native_SafePaths()
    {
        string J(string p) => string.Join("|", SevenZipNative.SafePathParts(p));
        Eq("a|b", J("../../a/b"), "去掉 ..");
        Eq("x|y", J("/x/./y"), "去掉开头的斜杠和 .");
        Eq("C_|Windows|z", J("C:\\Windows\\z"), "去掉盘符");
        Eq("a_b", J("a:b"), "替换冒号");
        Eq("_CON.txt", J("CON.txt"), "保留名");
        Eq("name", J("name. "), "去掉结尾的点和空格");
    }

    public async Task T_Native_ExtractStop()
    {
        if (!OperatingSystem.IsWindows()) return;
        var data = new byte[30_000_000];
        new Random(4).NextBytes(data);
        Directory.CreateDirectory(Out("src"));
        File.WriteAllBytes(Out("src/huge.bin"), data);
        var path = await MakeArchive(Out("huge.7z"), new[] { Out("src/huge.bin") }, level: 1);
        // 解到一部分时按停止
        using var cts = new CancellationTokenSource();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await SevenZipNative.ExtractAsync(_sevenZip, new[] { path }, Constants.FakePassword, Out("huge-out"),
            Array.Empty<string>(), null, p => { if (p >= 1) cts.Cancel(); }, cts.Token);
        Eq(ResultKind.UserStopped, r?.Kind, "停止");
        True(sw.ElapsedMilliseconds < 5000, $"停止应很快生效，实际 {sw.ElapsedMilliseconds} ms");
    }

    // ---------- 整理方式 ----------

    private void NoTempLeft() =>
        True(!Directory.EnumerateDirectories(_work).Any(d => Path.GetFileName(d).StartsWith(Constants.TempFolderPrefix)), "临时文件夹应删除");

    public async Task T_Tidy_SingleFileChain()
    {
        var file = CopyAsset("智能解压测试（单文件）.zip");
        var env = MakeEnv();
        var (_, items) = await Run(env, file);
        True(File.Exists(Out("智能解压测试（单文件）/智能解压单文件测试成功.txt")), "单个文件也放进同名文件夹，去掉中间的空壳");
        Eq(Out("智能解压测试（单文件）"), items[0].ExtractPath);
        NoTempLeft();
    }

    public async Task T_Tidy_NestedFolders()
    {
        var file = CopyAsset("解散文件夹测试（移动到顶层目录）.zip");
        var env = MakeEnv();
        await Run(env, file);
        var dest = Out("解散文件夹测试（移动到顶层目录）");
        True(File.Exists(Path.Combine(dest, "新建文本文档.txt")) && File.Exists(Path.Combine(dest, "新建文本文档 (2).txt")),
            "资料/外层/中间/{x,y} 应变成 资料/{x,y}：" + string.Join(",", Directory.GetFileSystemEntries(dest).Select(Path.GetFileName)));
        Eq(0, Directory.GetDirectories(dest).Length, "不应留下空壳文件夹");
    }

    public async Task T_Tidy_KeepsRealStructure()
    {
        var file = CopyAsset("智能解压测试（双目录）.zip");
        var env = MakeEnv();
        await Run(env, file);
        var dest = Out("智能解压测试（双目录）");
        True(File.Exists(Path.Combine(dest, "层级2", "新建文本文档.txt")), "第一层有多个项目时保留其下的结构");
        True(Directory.Exists(Path.Combine(dest, "层级2-2")), "空文件夹也是原有结构的一部分");
    }

    public async Task T_Tidy_MultipleTopItems()
    {
        var a = WriteFile("src/a.txt", "a");
        var b = WriteFile("src/b.txt", "b");
        var archive = await MakeArchive(Out("多项.7z"), new[] { a, b });
        var env = MakeEnv();
        await Run(env, archive);
        True(File.Exists(Out("多项/a.txt")) && File.Exists(Out("多项/b.txt")), "顶层多个项目应放入同名文件夹");
    }

    public async Task T_Tidy_TwoTopFolders()
    {
        var file = CopyAsset("直接解压测试（双目录）.zip");
        var env = MakeEnv();
        await Run(env, file);
        True(File.Exists(Out("直接解压测试（双目录）/直接解压测试双目录成功1/新建文本文档.txt")), "两个文件夹都放进同名文件夹");
        True(Directory.Exists(Out("直接解压测试（双目录）/直接解压测试双目录成功2")), "第二个文件夹");
    }

    public async Task T_Tidy_ExistingFolderGetsNumber()
    {
        var file = CopyAsset("解压到同名目录测试（单文件不同名）.zip");
        Directory.CreateDirectory(Out("解压到同名目录测试（单文件不同名）"));
        var env = MakeEnv();
        await Run(env, file);
        True(Directory.Exists(Out("解压到同名目录测试（单文件不同名） (1)")), "已存在同名文件夹时应编号");
    }

    public async Task T_Flatten()
    {
        var file = CopyAsset("解散文件夹测试（移动文件）.zip");
        var env = MakeEnv(s => s.Layout = ExtractLayoutMode.Flatten);
        var (_, items) = await Run(env, file);
        var dest = items[0].ExtractPath!;
        Eq(Out("解散文件夹测试（移动文件）"), dest);
        Eq(0, Directory.GetDirectories(dest).Length, "不应再有子文件夹");
        Eq(3, Directory.GetFiles(dest).Length, "文件应全部平铺：" + string.Join(",", Directory.GetFiles(dest).Select(Path.GetFileName)));
        NoTempLeft();
    }

    public async Task T_Flatten_SameNamesGetNumbers()
    {
        var a = WriteFile("src/一/同名.txt", "1");
        var b = WriteFile("src/二/同名.txt", "2");
        var archive = await MakeArchive(Out("重名.7z"), new[] { Path.GetDirectoryName(a)!, Path.GetDirectoryName(b)! });
        var env = MakeEnv(s => s.Layout = ExtractLayoutMode.Flatten);
        await Run(env, archive);
        Eq(2, Directory.GetFiles(Out("重名")).Length, "重名文件都应保留：" + string.Join(",", Directory.GetFiles(Out("重名")).Select(Path.GetFileName)));
    }

    // ---------- 过滤、递归、分卷、后续处理 ----------

    public async Task T_Filter()
    {
        var file = CopyAsset("文件过滤测试.zip");
        var env = MakeEnv(s =>
        {
            s.RunMode = ArchiveMode.Extract;
            s.FilterEnabled = true; s.FilterRules = new() { "*.xls*" };
        });
        var (_, items) = await Run(env, file);
        var files = Directory.GetFiles(items[0].ExtractPath!, "*", SearchOption.AllDirectories);
        True(files.Length > 0 && !files.Any(f => f.Contains(".xls")), string.Join(",", files.Select(Path.GetFileName)));
    }

    public async Task T_Recursive()
    {
        var file = CopyAsset("递归解压测试.zip");
        var env = MakeEnv();
        var (summary, items) = await Run(env, file);
        True(items.Count >= 2, $"应递归处理嵌套压缩包，实际 {items.Count} 个");
        True(items.All(i => i.Result.IsSuccess), string.Join(",", items.Select(i => i.Result.Text)));
        Eq(items.Count, summary.Success);
    }

    /// <summary>
    /// 性能基线：一个装着大量小文件、里面还套着一个压缩包的 zip。
    /// 分别测 7z.dll 直接解压的耗时，和完整流程（解压、整理、递归解压、移到回收站）的耗时。
    /// </summary>
    public async Task T_Perf_ManySmallFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        const int count = 10_000;
        var src = Out("many");
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(src, "d" + i % 50, $"f{i}.txt");
            if (i < 50) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "small file " + i);
        }
        await MakeArchive(Out("inner.zip"), new[] { Path.Combine(src, "d0") }, type: "zip", level: 1);
        File.Move(Out("inner.zip"), Path.Combine(src, "inner.zip"));
        var outer = await MakeArchive(Out("many.zip"), new[] { src }, type: "zip", level: 1);
        Directory.Delete(src, true);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await SevenZipNative.ExtractAsync(_sevenZip, new[] { outer }, Constants.FakePassword, Out("direct"),
            Array.Empty<string>(), null, null, CancellationToken.None);
        var directMs = sw.ElapsedMilliseconds;
        True(r is { IsSuccess: true }, "7z.dll 解压：" + r?.Kind + r?.Detail);
        Directory.Delete(Out("direct"), true);

        // 同一台机器上 7z.exe 的耗时作参照：CI 机器每次快慢不同，看比值才有意义
        sw.Restart();
        var viaExe = await _client.ExtractAsync(outer, Constants.FakePassword, Out("exe"), Array.Empty<string>(), null, null, CancellationToken.None);
        var exeMs = sw.ElapsedMilliseconds;
        True(viaExe.IsSuccess, "7z.exe 解压：" + viaExe.Kind);
        Directory.Delete(Out("exe"), true);

        var env = MakeEnv(s => { s.RunMode = ArchiveMode.Extract; s.ExtractNested = true; });
        sw.Restart();
        var (summary, items) = await Run(env, outer);
        var fullMs = sw.ElapsedMilliseconds;
        True(items.Count >= 2 && items.All(i => i.Result.IsSuccess),
            "应解压外层和内层：" + string.Join(",", items.Select(i => i.Result.Text)));
        Console.WriteLine($"PERF {count} 个小文件：7z.exe 参照 {exeMs} ms；7z.dll 直接解压 {directMs} ms；" +
                          $"完整流程（含整理、递归、回收站）{fullMs} ms，比直接解压多 {fullMs - directMs} ms，共 {summary.Total} 个压缩包");
    }

    public async Task T_Volumes_GroupAndDelete()
    {
        var big = WriteFile("src/big.bin", new string('z', 10));
        var rnd = new Random(1);
        var bytes = new byte[300_000];
        rnd.NextBytes(bytes);
        File.WriteAllBytes(big, bytes);
        await MakeArchive(Out("vol.7z"), new[] { big }, "vpw", volumeSize: "100k");
        var vols = Directory.GetFiles(_work, "vol.7z.*");
        True(vols.Length >= 3, "应生成多个分卷");
        var env = MakeEnv();
        env.Passwords.Add(new[] { "vpw" });
        // 只拖入中间一个分卷，也应找到整组并处理
        var (summary, items) = await Run(env, vols.OrderBy(v => v).ElementAt(1));
        Eq(1, items.Count, "分卷应合并为一个任务");
        True(items[0].Result.IsSuccess, items[0].Result.Text);
        Eq(vols.Length, items[0].Members.Count, "成员数");
        True(File.Exists(Out("vol/big.bin")), "应解压出文件");
        Eq(0, Directory.GetFiles(_work, "vol.7z.*").Length, "成功后所有分卷都应移到回收站");
        True(items[0].SourceRecycled, "应标记已移到回收站");
        Eq(1, summary.Success);
    }

    public async Task T_MissingVolume()
    {
        var big = WriteFile("src/big.bin", "");
        var bytes = new byte[300_000];
        new Random(2).NextBytes(bytes);
        File.WriteAllBytes(big, bytes);
        await MakeArchive(Out("mv.7z"), new[] { big }, volumeSize: "100k");
        File.Delete(Out("mv.7z.002"));
        var env = MakeEnv(s => s.RunMode = ArchiveMode.Extract);
        var (_, items) = await Run(env, Out("mv.7z.001"));
        True(!items[0].Result.IsSuccess, "缺少分卷不应成功");
        True(!Directory.EnumerateDirectories(_work).Any(d => Path.GetFileName(d).StartsWith(Constants.TempFolderPrefix)), "失败时临时文件夹应删除");
    }

    public async Task T_FailureKeepsSource()
    {
        var file = CopyAsset("解压密码123 从文件名中读取密码.7z");
        var env = MakeEnv();
        var (_, items) = await Run(env, file);
        Eq(ResultKind.WrongPassword, items[0].Result.Kind);
        True(File.Exists(file), "失败时压缩包保持不动");
        True(!items[0].SourceRecycled, "失败时不应移到回收站");
    }

    // ---------- 扩展名不对的压缩包：不改名，直接按内容解压 ----------

    public async Task T_DisguisedExtension_ExtractsWithoutRename()
    {
        var src = WriteFile("src/e.txt", "e");
        var archive = await MakeArchive(Out("p.7z"), new[] { src });
        File.Move(archive, Out("伪装.dll"));
        var zip = await MakeArchive(Out("z.zip"), new[] { src }, type: "zip");
        File.Copy(zip, Out("文档.docx"));
        File.Move(zip, Out("资源.zip删除"));
        File.WriteAllBytes(Out("真的.dll"), new byte[] { (byte)'M', (byte)'Z', 0, 0, 1, 2, 3 });
        Directory.Delete(Out("src"), true);
        var env = MakeEnv();
        var (_, items) = await Run(env, _work);
        True(File.Exists(Out("伪装/e.txt")), "7z 数据的 dll 应直接解压");
        True(File.Exists(Out("资源/e.txt")), "扩展名被改过的 zip 应直接解压");
        True(File.Exists(Out("文档.docx")), "Office 文档不应处理");
        True(File.Exists(Out("真的.dll")), "真正的 dll 不应处理");
        Eq(2, items.Count, string.Join(",", items.Select(i => Path.GetFileName(i.FilePath))));
        True(!File.Exists(Out("伪装.7z")) && !File.Exists(Out("资源.zip")), "不应改用户的文件名");
    }

    public async Task T_PrefixedDisguise_IsNotProcessed()
    {
        // 前面拼接了视频数据的伪装文件：文件开头不是压缩数据，不处理
        var src = WriteFile("src/v.txt", "v");
        var archive = await MakeArchive(Out("v.7z"), new[] { src });
        var video = new byte[5000];
        new Random(3).NextBytes(video);
        File.WriteAllBytes(Out("视频.mp4"), video.Concat(File.ReadAllBytes(archive)).ToArray());
        File.Delete(archive);
        var env = MakeEnv();
        var (summary, _) = await Run(env, Out("视频.mp4"));
        Eq(0, summary.Total);
        True(File.Exists(Out("视频.mp4")), "不应改动");
    }

    // ---------- 队列、终止、存储 ----------

    public async Task T_QueueWhileRunning()
    {
        var env = MakeEnv(s => s.RunMode = ArchiveMode.Test);
        var a = CopyAsset("测试模式 将密码写入文件名（无密码）.zip", "a");
        var b = CopyAsset("解压删除原文件测试.zip", "b");
        var items = new List<ArchiveItem>();
        var done = new TaskCompletionSource<RunSummary>();
        env.Engine.ItemFinished += (i, _) => { lock (items) items.Add(i); };
        env.Engine.RunFinished += s => done.TrySetResult(s);
        env.Engine.Enqueue(new[] { a });
        env.Engine.Enqueue(new[] { b }); // 运行中继续拖入
        var summary = await done.Task.WaitAsync(TimeSpan.FromMinutes(1));
        Eq(2, summary.Success, "两批都应处理：" + string.Join(",", items.Select(i => i.Result.Text)));
    }

    public async Task T_StopNow()
    {
        var bytes = new byte[40_000_000];
        new Random(4).NextBytes(bytes);
        var big = Out("src/huge.bin");
        Directory.CreateDirectory(Out("src"));
        File.WriteAllBytes(big, bytes);
        var archive = await MakeArchive(Out("huge.7z"), new[] { big }, level: 0);
        File.Delete(big);
        var env = MakeEnv(s => s.RunMode = ArchiveMode.Extract);
        var done = new TaskCompletionSource<RunSummary>();
        var items = new List<ArchiveItem>();
        env.Engine.ItemFinished += (i, _) => items.Add(i);
        env.Engine.RunFinished += s => done.TrySetResult(s);
        env.Engine.StepChanged += step => { if (step == "解压") env.Engine.StopNow(); };
        env.Engine.Enqueue(new[] { archive });
        var summary = await done.Task.WaitAsync(TimeSpan.FromMinutes(1));
        True(summary.Stopped, "应标记为已终止");
        Eq(ResultKind.UserStopped, items[0].Result.Kind);
        True(!Directory.EnumerateDirectories(_work).Any(d => Path.GetFileName(d).StartsWith(Constants.TempFolderPrefix)), "终止后临时文件夹应删除");
        True(summary.Remaining.Contains(archive), "被打断的文件应能继续");
        True(File.Exists(archive), "停止时压缩包保持不动");
    }

    public async Task T_StopAfterCurrent_KeepsRemaining()
    {
        var env = MakeEnv(s => s.RunMode = ArchiveMode.Test);
        var a = CopyAsset("测试模式 将密码写入文件名（无密码）.zip", "a");
        var b = CopyAsset("解压删除原文件测试.zip", "b");
        var done = new TaskCompletionSource<RunSummary>();
        env.Engine.ItemStarted += (i, _, _) => { if (i == 1) env.Engine.StopAfterCurrent(); };
        env.Engine.RunFinished += s => done.TrySetResult(s);
        env.Engine.Enqueue(new[] { a, b });
        var summary = await done.Task.WaitAsync(TimeSpan.FromMinutes(1));
        True(summary.Stopped, "应标记为已停止");
        Eq(1, summary.Success, "当前文件应处理完");
        Eq(b, string.Join("|", summary.Remaining), "剩下的文件");
    }

    public void T_PasswordStore_OrderAndPersist()
    {
        var path = Out("p.json");
        var store = new PasswordStore(path, Out("bk"));
        store.Add(new[] { "a", "b", "c" });
        store.IncreaseUseCount(new[] { "c" });
        store.IncreaseUseCount(new[] { "c", "b" });
        var reopened = new PasswordStore(path, Out("bk"));
        Eq("c,b,a", string.Join(",", reopened.GetOrdered()));
        reopened.Delete(new[] { "a" });
        Eq(2, new PasswordStore(path, Out("bk")).Count);
        True(Directory.GetFiles(Out("bk")).Length == 1, "删除前应备份");
    }

    public void T_History_KeepLatest()
    {
        var dir = Out("keep");
        var h = new HistoryStore(dir);
        var start = DateTime.Now.AddDays(-3);
        for (var i = 0; i < 8; i++)
            h.Add(new HistoryRecord { Time = start.AddHours(i * 12), FilePath = $"D:/x/{i}.zip", State = ResultState.Success, ResultText = "成功" });
        h.KeepLatest(5);
        var left = h.Query();
        Eq(5, left.Count, "只留 5 条");
        Eq("D:/x/7.zip", left[0].FilePath, "最新的在最前");
        Eq("D:/x/3.zip", left[4].FilePath, "最旧的被删掉");
        // 重新读文件，磁盘上也只剩 5 条
        Eq(5, new HistoryStore(dir).Query().Count, "磁盘上只剩 5 条");
        h.KeepLatest(5);
        Eq(5, h.Query().Count, "再次调用不变");
    }

    public void T_History_QueryAndFilter()
    {
        var h = new HistoryStore(Out("h"));
        h.Add(new HistoryRecord { Time = DateTime.Now.AddDays(-1), FilePath = "D:/x/一.7z", State = ResultState.Success, ResultText = "成功" });
        h.Add(new HistoryRecord { Time = DateTime.Now, FilePath = "D:/x/二.zip", State = ResultState.Fail, ResultText = "未找到密码" });
        Eq(2, h.Query().Count);
        Eq(1, h.Query("二").Count);
        Eq(1, h.Query(state: ResultState.Success).Count);
        Eq("D:/x/二.zip", h.Query()[0].FilePath, "倒序");
    }

    public void T_SettingsPersist()
    {
        var path = Out("s.json");
        var store = new SettingsStore(path);
        store.Update(s => { s.Layout = ExtractLayoutMode.Flatten; s.FilterRules.Add("广告.*"); });
        var again = new SettingsStore(path).Snapshot();
        Eq(ExtractLayoutMode.Flatten, again.Layout);
        Eq("*.txt|*.html|广告.*", string.Join("|", again.FilterRules), "排除规则预填 *.txt、*.html");
        True(!again.FilterEnabled, "排除规则默认关闭");
        True(File.ReadAllText(path).Contains("\"Flatten\""), "枚举应以文本保存，便于人工查看");
    }

    public void T_SettingsOldFileDefaults()
    {
        // 旧设置文件默认存的是只找密码、不递归，新版不应沿用
        var path = WriteFile("old.json", "{\"Mode\":\"Test\",\"RecursiveExtract\":false,\"ExtractMode\":\"Direct\",\"TopMost\":true,\"WatchIncludeSubfolders\":false,\"WatchFolders\":[\"D:\\\\dl\"]}");
        var s = new SettingsStore(path).Snapshot();
        Eq(ArchiveMode.Extract, s.RunMode);
        True(s.ExtractNested, "递归解压默认开启");
        Eq(ExtractLayoutMode.Tidy, s.Layout);
        Eq("D:\\dl", string.Join("|", s.WatchFolders), "仍然有效的设置应保留，已删除的设置项不影响读取");
    }

    public async Task T_Watcher()
    {
        var watchDir = Out("watch");
        Directory.CreateDirectory(watchDir);
        var env = MakeEnv(s => { s.RunMode = ArchiveMode.Extract; });
        using var watcher = new FolderWatcher(env.Engine) { Interval = TimeSpan.FromMilliseconds(200), StableChecks = 1 };
        watcher.Apply(new AppSettings { WatchEnabled = true, WatchFolders = new() { watchDir } });
        var done = new TaskCompletionSource<RunSummary>();
        env.Engine.RunFinished += s => done.TrySetResult(s);
        File.Copy(Path.Combine(Assets, "解压删除原文件测试.zip"), Path.Combine(watchDir, "w.zip"));
        var summary = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Eq(1, summary.Success);
        True(File.Exists(Path.Combine(watchDir, "w", "新建文本文档.txt")), "应自动解压");
        // 解压产生的新文件不应再次触发处理
        await Task.Delay(1500);
        Eq(1, env.History.Query().Count, "不应重复处理");
    }

    /// <summary>监视文件夹总是包含各级子文件夹。</summary>
    public async Task T_Watcher_Subfolders()
    {
        var watchDir = Out("watch");
        var deep = Path.Combine(watchDir, "二级", "三级");
        Directory.CreateDirectory(deep);
        var env = MakeEnv(s => { s.RunMode = ArchiveMode.Extract; });
        using var watcher = new FolderWatcher(env.Engine) { Interval = TimeSpan.FromMilliseconds(200), StableChecks = 1 };
        watcher.Apply(new AppSettings { WatchEnabled = true, WatchFolders = new() { watchDir } });
        var done = new TaskCompletionSource<RunSummary>();
        env.Engine.RunFinished += s => done.TrySetResult(s);
        File.Copy(Path.Combine(Assets, "解压删除原文件测试.zip"), Path.Combine(deep, "w.zip"));
        var summary = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Eq(1, summary.Success);
        True(File.Exists(Path.Combine(deep, "w", "新建文本文档.txt")), "三级子文件夹里的压缩包应自动解压");
        await Task.Delay(1500);
        Eq(1, env.History.Query().Count, "解压出的文件不应再次处理");
    }

    public async Task T_SingleInstance_Forwards()
    {
        var name = "OnlyUnzipTest" + Guid.NewGuid().ToString("N")[..6];
        using var first = SingleInstance.TryStart(name, Array.Empty<string>());
        True(first is not null, "第一个实例应成功");
        var got = new TaskCompletionSource<IReadOnlyList<string>>();
        first!.ArgumentsReceived += a => got.TrySetResult(a);
        var second = await Task.Run(() => SingleInstance.TryStart(name, new[] { "/x/a.7z", "/x/b 1.zip" }));
        True(second is null, "第二个实例应转发后退出");
        var received = await got.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Eq("/x/a.7z|/x/b 1.zip", string.Join("|", received));
    }

    public void T_CommandLineQuoting()
    {
        var line = SevenZipClient.BuildWindowsCommandLine(new[] { "x", "-pa b", "--", @"C:\a b\c.7z", "-oD:\\out" });
        Eq("x \"-pa b\" -- \"C:\\a b\\c.7z\" -oD:\\out", line);
    }

    // ---------- 一键更新 ----------

    private static string ReleaseJson(string tag, string asset = Updater.AssetName, bool prerelease = false,
        string? digest = null) =>
        "{\"tag_name\":\"" + tag + "\",\"prerelease\":" + (prerelease ? "true" : "false") +
        ",\"html_url\":\"https://example.com/r\",\"assets\":[{\"name\":\"other.txt\",\"browser_download_url\":\"https://x/o\",\"size\":1}," +
        "{\"name\":\"" + asset + "\",\"browser_download_url\":\"https://x/z\",\"size\":123" +
        (digest is null ? "" : ",\"digest\":\"" + digest + "\"") + "}]}";

    public void T_Update_ParseRelease()
    {
        var current = new Version(0, 4, 0, 0);
        var info = Updater.ParseRelease(ReleaseJson("v0.5.0", digest: "sha256:ABCDEF"), current);
        True(info is not null, "有新版本时应返回");
        Eq(new Version(0, 5, 0), info!.Version);
        Eq("https://x/z", info.DownloadUrl);
        Eq(123L, info.Size);
        Eq("abcdef", info.Sha256);
        Eq("https://example.com/r", info.PageUrl);
        True(Updater.ParseRelease(ReleaseJson("v0.4.0"), current) is null, "同一版本不算新版本");
        True(Updater.ParseRelease(ReleaseJson("v0.4"), current) is null, "v0.4 等于 0.4.0");
        True(Updater.ParseRelease(ReleaseJson("v0.3.9"), current) is null, "旧版本不算新版本");
        True(Updater.ParseRelease(ReleaseJson("v0.5.0", prerelease: true), current) is null, "预发布版不提示");
        True(Updater.ParseRelease(ReleaseJson("v0.5.0", asset: "x.zip"), current) is null, "没有发布包时不提示");
        True(Updater.ParseRelease(ReleaseJson("nightly"), current) is null, "不是版本号时不提示");
        Eq(new Version(0, 10, 0), Updater.ParseRelease(ReleaseJson("v0.10.0"), new Version(0, 9, 1))!.Version, "按数字比较");
    }

    public void T_Update_ParsePatch()
    {
        const string json = """
            {"tag_name":"v9.0.0","html_url":"https://p","assets":[
              {"name":"BetterUnzip-win-x64.zip","browser_download_url":"https://full","size":100,"digest":"sha256:AA"},
              {"name":"BetterUnzip-win-x64-patch.zip","browser_download_url":"https://patch","size":5,"digest":"sha256:BB"},
              {"name":"BetterUnzip-win-x64-files.json","browser_download_url":"https://files","size":9}]}
            """;
        var info = Updater.ParseRelease(json, new Version(1, 0, 0))!;
        Eq("https://full", info.DownloadUrl, "默认是完整包");
        Eq("https://patch", info.Patch?.Url, "小包");
        Eq("bb", info.Patch?.Sha256, "小包校验");
        Eq("https://files", info.ManifestUrl, "清单");
        True(!info.IsPatch, "还没选小包");
        var noManifest = Updater.ParseRelease(json.Replace("BetterUnzip-win-x64-files.json", "other.json"), new Version(1, 0, 0))!;
        True(noManifest.Patch is null, "没有清单时不用小包");
    }

    public void T_Update_PatchOnlyWhenItCovers()
    {
        var app = MakeInstalledApp();
        string Sha(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        string Manifest(string aDll) => $$"""
            {"files":{"BetterUnzip.exe":"{{Sha("new exe")}}","a.dll":"{{Sha(aDll)}}","7-Zip/7z.dll":"{{Sha("old 7z")}}",
                      "data/x.json":"{{Sha("whatever")}}"},
             "patch":["BetterUnzip.exe"]}
            """;
        var same = Updater.ParseManifest(Manifest("old a"))!;
        True(Updater.PatchCovers(same, app), "只有小包里的文件变了：用小包");
        var changed = Updater.ParseManifest(Manifest("new a"))!;
        True(!Updater.PatchCovers(changed, app), "运行库也变了：用完整包");
        File.Delete(Path.Combine(app, "7-Zip", "7z.dll"));
        True(!Updater.PatchCovers(same, app), "本机少了文件：用完整包");
        True(Updater.ParseManifest("{}") is null, "空清单");
        True(Updater.ParseManifest("not json") is null, "坏清单");
    }

    public void T_Update_VerifyRejectsBrokenDownload()
    {
        var file = WriteFile("dl.zip", "12345");
        var ok = new UpdateInfo(new Version(1, 0, 0), "", "", 5,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("12345"))).ToLowerInvariant());
        Updater.Verify(file, ok);
        var threw = false;
        try { Updater.Verify(file, ok with { Size = 6 }); }
        catch (InvalidDataException) { threw = true; }
        True(threw, "大小不对应报错");
        True(!File.Exists(file), "不完整的下载应删掉");
        file = WriteFile("dl2.zip", "12345");
        threw = false;
        try { Updater.Verify(file, ok with { Sha256 = new string('0', 64) }); }
        catch (InvalidDataException) { threw = true; }
        True(threw, "SHA-256 不对应报错");
    }

    /// <summary>做一个发布包：files 的键是包内相对路径。</summary>
    private string MakePackage(string name, Dictionary<string, string> files)
    {
        var src = Path.Combine(_work, name + "-src");
        foreach (var (rel, content) in files)
        {
            var path = Path.Combine(src, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        var zip = Path.Combine(_work, name + ".zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(src, zip);
        return zip;
    }

    private string MakeInstalledApp()
    {
        var app = Path.Combine(_work, "app");
        foreach (var (rel, content) in new Dictionary<string, string>
                 {
                     ["BetterUnzip.exe"] = "old exe",
                     ["a.dll"] = "old a",
                     ["7-Zip/7z.dll"] = "old 7z",
                     ["only-in-old.txt"] = "old only",
                     ["data/settings.json"] = "my settings",
                     ["data/passwords.json"] = "my passwords",
                 })
        {
            var path = Path.Combine(app, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        return app;
    }

    private static string Read(string dir, string rel) => File.ReadAllText(Path.Combine(dir, rel));

    public void T_Update_ApplyKeepsData()
    {
        var app = MakeInstalledApp();
        var zip = MakePackage("new", new()
        {
            ["BetterUnzip.exe"] = "new exe",
            ["a.dll"] = "new a",
            ["7-Zip/7z.dll"] = "new 7z",
            ["Assets/new.ico"] = "new file",
            ["data/settings.json"] = "包里的 data 不应覆盖用户数据",
        });
        Updater.Apply(zip, app);
        Eq("new exe", Read(app, "BetterUnzip.exe"));
        Eq("new a", Read(app, "a.dll"));
        Eq("new 7z", Read(app, "7-Zip/7z.dll"));
        Eq("new file", Read(app, "Assets/new.ico"));
        Eq("my settings", Read(app, "data/settings.json"), "设置");
        Eq("my passwords", Read(app, "data/passwords.json"), "密码本");
        Eq("old only", Read(app, "only-in-old.txt"), "新版没有的文件保留不动");
        True(!Directory.Exists(Path.Combine(app, ".update")), "临时解压的文件夹应删掉");
        Eq("old exe", Read(app, "BetterUnzip.exe" + Updater.OldSuffix), "旧文件改名保留到下次启动");

        Eq(3, Updater.CleanupOld(app), "下次启动删掉三个旧文件");
        Eq(0, Directory.GetFiles(app, "*" + Updater.OldSuffix, SearchOption.AllDirectories).Length);
        Eq("my settings", Read(app, "data/settings.json"));

        // 连续更新两次：上次的旧文件还在时也能换
        Updater.Apply(MakePackage("new2", new() { ["BetterUnzip.exe"] = "v2" }), app);
        Updater.Apply(MakePackage("new3", new() { ["BetterUnzip.exe"] = "v3" }), app);
        Eq("v3", Read(app, "BetterUnzip.exe"));
    }

    public void T_Update_NestedFolderPackage()
    {
        var app = MakeInstalledApp();
        Updater.Apply(MakePackage("nested", new() { ["BetterUnzip/BetterUnzip.exe"] = "new exe" }), app);
        Eq("new exe", Read(app, "BetterUnzip.exe"));
        True(!File.Exists(Path.Combine(app, "BetterUnzip", "BetterUnzip.exe")), "多套的一层文件夹不应带进来");
    }

    public void T_Update_BadPackageChangesNothing()
    {
        var app = MakeInstalledApp();
        var threw = false;
        try { Updater.Apply(MakePackage("bad", new() { ["readme.txt"] = "x" }), app); }
        catch (InvalidDataException) { threw = true; }
        True(threw, "不是发布包应报错");
        Eq("old exe", Read(app, "BetterUnzip.exe"));
        Eq(0, Directory.GetFiles(app, "*" + Updater.OldSuffix, SearchOption.AllDirectories).Length);
        True(!Directory.Exists(Path.Combine(app, ".update")), "临时文件夹应删掉");
    }

    public void T_Update_FailureRollsBack()
    {
        var app = MakeInstalledApp();
        // 新版里的 b.dll 在旧版里是个文件夹，放不进去，模拟换到一半失败
        Directory.CreateDirectory(Path.Combine(app, "b.dll"));
        var zip = MakePackage("half", new()
        {
            ["BetterUnzip.exe"] = "new exe",
            ["a.dll"] = "new a",
            ["b.dll"] = "new b",
            ["c.dll"] = "new c",
            ["7-Zip/7z.dll"] = "new 7z",
        });
        var threw = false;
        try { Updater.Apply(zip, app); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { threw = true; }
        True(threw, "放不进去应报错");
        Eq("old exe", Read(app, "BetterUnzip.exe"));
        Eq("old a", Read(app, "a.dll"));
        Eq("old 7z", Read(app, "7-Zip/7z.dll"));
        True(!File.Exists(Path.Combine(app, "c.dll")), "新增的文件应撤掉");
        Eq(0, Directory.GetFiles(app, "*" + Updater.OldSuffix, SearchOption.AllDirectories).Length, "不留改名文件");
    }

    /// <summary>真实情况：程序正在运行，exe 和已加载的 7z.dll 都被占用。</summary>
    public void T_Update_ReplacesFilesInUse()
    {
        if (!OperatingSystem.IsWindows()) return;
        var app = MakeInstalledApp();
        var exe = Path.Combine(app, "BetterUnzip.exe");
        File.Copy(_sevenZip, exe, true); // 用 7z.exe 冒充正在运行的程序：从标准输入读数据，输入不结束就一直运行
        var dll = Path.Combine(app, "7-Zip", "7z.dll");
        File.Copy(Path.Combine(Path.GetDirectoryName(_sevenZip)!, "7z.dll"), dll, true);
        var lib = System.Runtime.InteropServices.NativeLibrary.Load(dll);
        using var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
        {
            ArgumentList = { "a", "-si", "--", Path.Combine(_work, "stdin.7z") },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        })!;
        Thread.Sleep(300);
        try
        {
            var deleteBlocked = false;
            try { File.Delete(exe); }
            catch (UnauthorizedAccessException) { deleteBlocked = true; }
            catch (IOException) { deleteBlocked = true; }
            True(deleteBlocked, "前提：运行中的 exe 不能直接删除");

            Updater.Apply(MakePackage("inuse", new() { ["BetterUnzip.exe"] = "new exe", ["7-Zip/7z.dll"] = "new 7z" }), app);
            Eq("new exe", Read(app, "BetterUnzip.exe"));
            Eq("new 7z", Read(app, "7-Zip/7z.dll"));
            True(!running.HasExited, "旧程序应继续运行");
            Updater.CleanupOld(app); // 仍在使用的旧文件删不掉，不应报错
            True(File.Exists(exe + Updater.OldSuffix), "占用中的旧 exe 留到下次删");
        }
        finally
        {
            running.Kill();
            running.WaitForExit();
            System.Runtime.InteropServices.NativeLibrary.Free(lib);
        }
        Thread.Sleep(200);
        Updater.CleanupOld(app);
        Eq(0, Directory.GetFiles(app, "*" + Updater.OldSuffix, SearchOption.AllDirectories).Length, "程序退出后旧文件都删掉");
    }
}
