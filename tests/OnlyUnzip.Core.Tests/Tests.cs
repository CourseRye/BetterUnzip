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
        bool encryptHeaders = false, string? volumeSize = null, string? type = null, int? level = null)
    {
        var args = new List<string> { "a", "-y" };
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

    public void T_FilenamePasswords()
    {
        var a = FilenamePasswords.Extract("解压密码123 从文件名中读取密码");
        True(a.Contains("123"), "应提取 123：" + string.Join(",", a));
        var b = FilenamePasswords.Extract("资源合集 #abc");
        True(b.Contains("abc"), "末尾的 #abc 应能提取：" + string.Join(",", b));
        var c = FilenamePasswords.Extract("合集【pass1】(pass2) PW:xyz 结尾");
        True(c.Contains("pass1") && c.Contains("pass2") && c.Contains("xyz"), string.Join(",", c));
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

    // ---------- 旧版数据迁移 ----------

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

    public void T_Migration_Full()
    {
        var env = MakeEnv();
        var report = LegacyMigrator.Migrate(Path.Combine(Fixtures, "legacy", "dir"), env.Settings, env.Passwords, env.History);
        True(report.Settings, "设置应导入");
        Eq(3, report.Passwords, "密码数");
        Eq(3, report.History, "历史数");
        var s = env.Settings.Snapshot();
        Eq(ArchiveMode.Extract, s.Mode);
        Eq(ExtractMode.SameFolder, s.ExtractMode);
        Eq(CoverMode.RenameNew, s.CoverMode);
        True(s.BreakFolderEnabled, "解散文件夹");
        Eq(BreakFolderMode.MoveFiles, s.BreakFolderMode);
        Eq(TextPosition.Right, s.WritePosition);
        Eq("[", s.WriteLeftText);
        Eq("广告.*|*.html", string.Join("|", s.FilterRules));
        Eq(PreFilterMode.WhiteList, s.PreFilterMode);
        Eq(2, s.WhiteList.Count);
        True(s.RecursiveExtract && s.TopMost && s.LegacyMigrated, "开关");
        Eq("123", env.Passwords.GetOrdered()[0], "使用次数最多的排第一");
        var all = env.History.Query();
        Eq(3, all.Count);
        Eq("D:/下载/b.zip", all[0].FilePath, "按时间倒序");
        Eq(ResultState.Fail, all[0].State);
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
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.SameFolder; });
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

    public async Task T_Test_PasswordFromFilename()
    {
        var file = CopyAsset("解压密码123 从文件名中读取密码.7z");
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Test; s.ReadPasswordFromFilename = true; });
        var (summary, items) = await Run(env, file);
        Eq(1, summary.Success, "成功数");
        Eq("123", items[0].Result.Password);
        Eq(1, env.Passwords.GetEntries().Single(e => e.Password == "123").UseCount, "使用次数应加一");
    }

    public async Task T_Test_WrongPasswordWithoutSource()
    {
        var file = CopyAsset("解压密码123 从文件名中读取密码.7z");
        var env = MakeEnv(s => s.Mode = ArchiveMode.Test);
        env.Passwords.Add(new[] { "x1", "x2", "x3" });
        var (_, items) = await Run(env, file);
        Eq(ResultKind.WrongPassword, items[0].Result.Kind);
    }

    public async Task T_Test_EncryptedHeadersManyPasswords()
    {
        var src = WriteFile("src/data.txt", new string('a', 5000));
        var archive = await MakeArchive(Out("he.7z"), new[] { src }, "right pw", encryptHeaders: true);
        var env = MakeEnv(s => s.Mode = ArchiveMode.Test);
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
        var env = MakeEnv(s => s.Mode = ArchiveMode.Test);
        env.Passwords.Add(new[] { "nope", "zipPW" });
        var (_, items) = await Run(env, archive);
        Eq("zipPW", items[0].Result.Password);
    }

    public async Task T_Test_NoPassword()
    {
        var file = CopyAsset("测试模式 将密码写入文件名（无密码）.zip");
        var env = MakeEnv(s => s.Mode = ArchiveMode.Test);
        var (_, items) = await Run(env, file);
        True(items[0].Result.IsSuccess, items[0].Result.Text);
        Eq("无密码", items[0].Result.PasswordText);
    }

    public async Task T_Test_WritePasswordToFilename()
    {
        var file = CopyAsset("测试模式 将密码写入文件名（123）.7z");
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Test; s.WritePasswordToFilenameOnTest = true; });
        env.Passwords.Add(new[] { "123" });
        await Run(env, file);
        True(File.Exists(Out("123 测试模式 将密码写入文件名（123）.7z")), string.Join(",", Directory.GetFiles(_work).Select(Path.GetFileName)));
    }

    public async Task T_SpecialCharacterPassword()
    {
        var pw = "a\"b c%PATH%&^|<>";
        var src = WriteFile("src/x.txt", "hello");
        var archive = await MakeArchive(Out("special.7z"), new[] { src }, pw, encryptHeaders: true);
        var env = MakeEnv(s => s.Mode = ArchiveMode.Extract);
        env.Passwords.Add(new[] { "other", pw });
        var (_, items) = await Run(env, archive);
        Eq(pw, items[0].Result.Password, items[0].Result.Text + items[0].Result.Detail);
        True(File.Exists(Out("x.txt")), "应解压出 x.txt");
    }

    public async Task T_FileNameWithShellCharacters()
    {
        var src = WriteFile("src/x.txt", "hello");
        var archive = await MakeArchive(Out("100%PATH% & ^ (1).7z"), new[] { src });
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.SameFolder; });
        var (_, items) = await Run(env, archive);
        True(items[0].Result.IsSuccess, items[0].Result.Text + items[0].Result.Detail);
        True(File.Exists(Out("100%PATH% & ^ (1)/x.txt")), "同名文件夹应保留原名");
    }

    // ---------- 解压模式 ----------

    public async Task T_Smart_SingleFileChain()
    {
        var file = CopyAsset("智能解压测试（单文件）.zip");
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.Smart; });
        var (_, items) = await Run(env, file);
        True(File.Exists(Out("智能解压单文件测试成功.txt")), "单文件应直接放出");
        Eq(Out("智能解压单文件测试成功.txt"), items[0].ExtractPath);
        True(!Directory.EnumerateDirectories(_work).Any(d => Path.GetFileName(d).StartsWith(Constants.TempFolderPrefix)), "临时文件夹应删除");
    }

    public async Task T_Smart_DoubleFolder()
    {
        var file = CopyAsset("智能解压测试（双目录）.zip");
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.Smart; });
        await Run(env, file);
        True(Directory.Exists(Out("智能解压双目录测试成功")), "应移出含多个项目的文件夹");
    }

    public async Task T_Smart_MultipleTopItems()
    {
        var a = WriteFile("src/a.txt", "a");
        var b = WriteFile("src/b.txt", "b");
        var archive = await MakeArchive(Out("多项.7z"), new[] { a, b });
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.Smart; });
        await Run(env, archive);
        True(File.Exists(Out("多项/a.txt")) && File.Exists(Out("多项/b.txt")), "顶层多个项目应放入同名文件夹");
    }

    public async Task T_SameFolder_SameNameUnwrap()
    {
        var file = CopyAsset("解压到同名目录测试（单目录与压缩文件同名）.zip");
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.SameFolder; });
        await Run(env, file);
        True(File.Exists(Out("解压到同名目录测试（单目录与压缩文件同名）/新建文本文档.txt")), "同名单层应去掉");
    }

    public async Task T_SameFolder_DifferentName()
    {
        var file = CopyAsset("解压到同名目录测试（单目录不同名）.zip");
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.SameFolder; });
        await Run(env, file);
        True(File.Exists(Out("解压到同名目录测试（单目录不同名）/解压到同名目录测试（单目录与压缩文件不同名）/新建文本文档.txt")), "不同名的文件夹应保留");
    }

    public async Task T_SameFolder_ExistingFolderGetsNumber()
    {
        var file = CopyAsset("解压到同名目录测试（单文件不同名）.zip");
        Directory.CreateDirectory(Out("解压到同名目录测试（单文件不同名）"));
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.SameFolder; });
        await Run(env, file);
        True(Directory.Exists(Out("解压到同名目录测试（单文件不同名） (1)")), "已存在同名文件夹时应编号");
    }

    public async Task T_Direct_TwoFolders()
    {
        var file = CopyAsset("直接解压测试（双目录）.zip");
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.Direct; });
        var (_, items) = await Run(env, file);
        True(Directory.Exists(Out("直接解压测试双目录成功1")) && Directory.Exists(Out("直接解压测试双目录成功2")), "两个文件夹应直接放出");
        Eq(_work, items[0].ExtractPath!.TrimEnd(Path.DirectorySeparatorChar), "多项时结果路径为目标文件夹");
    }

    public async Task T_OutputFolder()
    {
        var file = CopyAsset("解压删除原文件测试.zip");
        var output = Out("输出");
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.OutputFolderEnabled = true; s.OutputFolder = output; });
        await Run(env, file);
        True(File.Exists(Path.Combine(output, "新建文本文档.txt")), "应解压到指定目录（智能解压会放出单个文件）");
    }

    // ---------- 解散文件夹 ----------

    private async Task<string> BreakTest(string asset, BreakFolderMode mode)
    {
        var file = CopyAsset(asset);
        var env = MakeEnv(s =>
        {
            s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.SameFolder;
            s.BreakFolderEnabled = true; s.BreakFolderMode = mode;
        });
        var (_, items) = await Run(env, file);
        True(items[0].Result.IsSuccess, items[0].Result.Text + items[0].Result.Detail);
        return items[0].ExtractPath!;
    }

    public async Task T_Break_MoveFiles()
    {
        var path = await BreakTest("解散文件夹测试（移动文件）.zip", BreakFolderMode.MoveFiles);
        True(Directory.GetDirectories(path).Length == 0, "不应再有子文件夹");
        True(Directory.GetFiles(path).Length >= 2, "文件应全部平铺：" + string.Join(",", Directory.GetFiles(path).Select(Path.GetFileName)));
    }

    public async Task T_Break_MoveToTop()
    {
        var path = await BreakTest("解散文件夹测试（移动到顶层目录）.zip", BreakFolderMode.MoveToTop);
        True(!Directory.Exists(Path.Combine(path, "层级1")), "中间层应删除");
        True(Directory.EnumerateFileSystemEntries(path).Count() >= 2, "底层内容应移到顶层");
    }

    public async Task T_Break_MoveBottom()
    {
        var path = await BreakTest("解散文件夹测试（移动底层目录）.zip", BreakFolderMode.MoveBottom);
        Eq("解散文件夹移动底层目录测试成功", Path.GetFileName(path));
        True(!Directory.Exists(Out("解散文件夹测试（移动底层目录）")), "原外层文件夹应删除");
    }

    // ---------- 过滤、递归、分卷、后续处理 ----------

    public async Task T_Filter()
    {
        var file = CopyAsset("文件过滤测试.zip");
        var env = MakeEnv(s =>
        {
            s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.SameFolder;
            s.FilterEnabled = true; s.FilterRules = new() { "*.xls*" };
        });
        var (_, items) = await Run(env, file);
        var files = Directory.GetFiles(items[0].ExtractPath!, "*", SearchOption.AllDirectories);
        True(files.Length > 0 && !files.Any(f => f.Contains(".xls")), string.Join(",", files.Select(Path.GetFileName)));
    }

    public async Task T_Recursive()
    {
        var file = CopyAsset("递归解压测试.zip");
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.RecursiveExtract = true; s.ExtractMode = ExtractMode.SameFolder; });
        var (summary, items) = await Run(env, file);
        True(items.Count >= 2, $"应递归处理嵌套压缩包，实际 {items.Count} 个");
        True(items.All(i => i.Result.IsSuccess), string.Join(",", items.Select(i => i.Result.Text)));
        Eq(items.Count, summary.Success);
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
        var env = MakeEnv(s =>
        {
            s.Mode = ArchiveMode.Extract; s.AfterSuccessEnabled = true; s.DeleteSourceOnSuccess = true;
        });
        env.Passwords.Add(new[] { "vpw" });
        // 只拖入中间一个分卷，也应找到整组并处理
        var (summary, items) = await Run(env, vols.OrderBy(v => v).ElementAt(1));
        Eq(1, items.Count, "分卷应合并为一个任务");
        True(items[0].Result.IsSuccess, items[0].Result.Text);
        Eq(vols.Length, items[0].Members.Count, "成员数");
        True(File.Exists(Out("big.bin")), "应解压出文件");
        Eq(0, Directory.GetFiles(_work, "vol.7z.*").Length, "所有分卷都应删除");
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
        var env = MakeEnv(s => s.Mode = ArchiveMode.Extract);
        var (_, items) = await Run(env, Out("mv.7z.001"));
        True(!items[0].Result.IsSuccess, "缺少分卷不应成功");
        True(!Directory.EnumerateDirectories(_work).Any(d => Path.GetFileName(d).StartsWith(Constants.TempFolderPrefix)), "失败时临时文件夹应删除");
    }

    public async Task T_FailureActions()
    {
        var file = CopyAsset("解压密码123 从文件名中读取密码.7z");
        var failDir = Out("失败");
        var env = MakeEnv(s =>
        {
            s.Mode = ArchiveMode.Extract; s.AfterFailureEnabled = true;
            s.MoveSourceOnFailure = true; s.MoveSourceOnFailurePath = failDir;
            s.InsertTextOnFailure = true; s.InsertTextOnFailureText = "[失败]"; s.InsertTextOnFailurePosition = TextPosition.Left;
        });
        await Run(env, file);
        True(File.Exists(Path.Combine(failDir, "[失败]解压密码123 从文件名中读取密码.7z")),
            string.Join(",", Directory.Exists(failDir) ? Directory.GetFiles(failDir).Select(Path.GetFileName) : Array.Empty<string>()));
    }

    public async Task T_SuccessActions_MoveAndInsert()
    {
        var file = CopyAsset("解压删除原文件测试.zip");
        var done = Out("完成");
        var env = MakeEnv(s =>
        {
            s.Mode = ArchiveMode.Extract; s.AfterSuccessEnabled = true;
            s.MoveSourceOnSuccess = true; s.MoveSourceOnSuccessPath = done;
            s.InsertTextOnSuccess = true; s.InsertTextOnSuccessText = "_ok"; s.InsertTextOnSuccessPosition = TextPosition.Right;
        });
        await Run(env, file);
        True(File.Exists(Path.Combine(done, "解压删除原文件测试_ok.zip")), "应移动并在右侧加文本");
    }

    // ---------- 自动改名 ----------

    public async Task T_KeywordRename_ThenExtract()
    {
        var src = WriteFile("src/k.txt", "k");
        var archive = await MakeArchive(Out("资源.7z"), new[] { src });
        var disguised = Out("资源.7z删除");
        File.Move(archive, disguised);
        var env = MakeEnv(s =>
        {
            s.Mode = ArchiveMode.Extract; s.RenameRulesEnabled = true;
            s.RenameRules = new() { new RenameRule { Find = "删除", Replace = "" } };
            s.FixExtension = false;
        });
        var (_, items) = await Run(env, disguised);
        Eq(Out("资源.7z"), items[0].FilePath, "应先改名");
        True(items[0].Result.IsSuccess, items[0].Result.Text);
        True(File.Exists(Out("k.txt")), "应解压");
    }

    public async Task T_KeywordRename_Conflict()
    {
        WriteFile("a.7z", "occupied");
        var other = WriteFile("a.7z删除", "x");
        var env = MakeEnv(s =>
        {
            s.Mode = ArchiveMode.Test; s.RenameRulesEnabled = true;
            s.RenameRules = new() { new RenameRule { Find = "删除", Replace = "" } };
        });
        var (_, items) = await Run(env, other);
        var conflict = items.Single(i => i.FilePath == other);
        Eq(ResultKind.Skip, conflict.Result.Kind);
        True(conflict.Result.Text.Contains("已存在"), conflict.Result.Text);
    }

    public async Task T_KeywordRename_Regex()
    {
        var src = WriteFile("src/r.txt", "r");
        var archive = await MakeArchive(Out("x.7z"), new[] { src });
        var disguised = Out("x.7删z");
        File.Move(archive, disguised);
        var env = MakeEnv(s =>
        {
            s.Mode = ArchiveMode.Test; s.RenameRulesEnabled = true;
            s.RenameRules = new() { new RenameRule { Find = @"\.7删z$", Replace = ".7z", IsRegex = true } };
        });
        var (_, items) = await Run(env, disguised);
        Eq(Out("x.7z"), items[0].FilePath);
    }

    public async Task T_ExtensionFix()
    {
        var src = WriteFile("src/e.txt", "e");
        var archive = await MakeArchive(Out("p.7z"), new[] { src });
        File.Move(archive, Out("伪装.dll"));
        var zip = await MakeArchive(Out("z.zip"), new[] { src }, type: "zip");
        File.Move(zip, Out("图片.webp"));
        File.Copy(zip.Replace("z.zip", "图片.webp"), Out("文档.docx"));
        File.WriteAllBytes(Out("真的.dll"), new byte[] { (byte)'M', (byte)'Z', 0, 0, 1, 2, 3 });
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Test; s.FixExtension = true; });
        await Run(env, _work);
        True(File.Exists(Out("伪装.7z")), "7z 数据的 dll 应改为 .7z");
        True(File.Exists(Out("图片.7z")), "zip 数据的 webp 应统一改为 .7z");
        True(File.Exists(Out("文档.docx")), "Office 文档不应改名");
        True(File.Exists(Out("真的.dll")), "真正的 dll 不应改名");
    }

    public async Task T_ExtensionFix_SkipsPrefixedDisguise()
    {
        // 前面拼接了视频数据的伪装文件：文件开头不是压缩数据，不改名
        var src = WriteFile("src/v.txt", "v");
        var archive = await MakeArchive(Out("v.7z"), new[] { src });
        var video = new byte[5000];
        new Random(3).NextBytes(video);
        File.WriteAllBytes(Out("视频.mp4"), video.Concat(File.ReadAllBytes(archive)).ToArray());
        File.Delete(archive);
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Test; s.FixExtension = true; s.TryUnknownFiletype = false; });
        await Run(env, Out("视频.mp4"));
        True(File.Exists(Out("视频.mp4")), "不应改名");
    }

    // ---------- 队列、终止、存储 ----------

    public async Task T_QueueWhileRunning()
    {
        var env = MakeEnv(s => s.Mode = ArchiveMode.Test);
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
        var env = MakeEnv(s => s.Mode = ArchiveMode.Extract);
        var done = new TaskCompletionSource<RunSummary>();
        var items = new List<ArchiveItem>();
        env.Engine.ItemFinished += (i, _) => items.Add(i);
        env.Engine.RunFinished += s => done.TrySetResult(s);
        env.Engine.StepChanged += step => { if (step.StartsWith("解压中")) env.Engine.StopNow(); };
        env.Engine.Enqueue(new[] { archive });
        var summary = await done.Task.WaitAsync(TimeSpan.FromMinutes(1));
        True(summary.Stopped, "应标记为已终止");
        Eq(ResultKind.UserStopped, items[0].Result.Kind);
        True(!Directory.EnumerateDirectories(_work).Any(d => Path.GetFileName(d).StartsWith(Constants.TempFolderPrefix)), "终止后临时文件夹应删除");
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
        store.Update(s => { s.ExtractMode = ExtractMode.Direct; s.RenameRules.Add(new RenameRule { Find = "删除" }); });
        var again = new SettingsStore(path).Snapshot();
        Eq(ExtractMode.Direct, again.ExtractMode);
        Eq("删除", again.RenameRules[0].Find);
        True(File.ReadAllText(path).Contains("\"Direct\""), "枚举应以文本保存，便于人工查看");
    }

    public async Task T_Watcher()
    {
        var watchDir = Out("watch");
        Directory.CreateDirectory(watchDir);
        var env = MakeEnv(s => { s.Mode = ArchiveMode.Extract; s.ExtractMode = ExtractMode.SameFolder; });
        using var watcher = new FolderWatcher(env.Engine) { Interval = TimeSpan.FromMilliseconds(200), StableChecks = 1 };
        watcher.Apply(new AppSettings { WatchEnabled = true, WatchFolders = new() { watchDir } });
        var done = new TaskCompletionSource<RunSummary>();
        env.Engine.RunFinished += s => done.TrySetResult(s);
        File.Copy(Path.Combine(Assets, "解压删除原文件测试.zip"), Path.Combine(watchDir, "w.zip"));
        var summary = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Eq(1, summary.Success);
        True(File.Exists(Path.Combine(watchDir, "w", "解压删除原文件测试", "新建文本文档.txt")), "应自动解压");
        // 解压产生的新文件不应再次触发处理
        await Task.Delay(1500);
        Eq(1, env.History.Query().Count, "不应重复处理");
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
}
