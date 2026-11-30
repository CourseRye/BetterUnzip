using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace OnlyUnzip.Core;

/// <summary>压缩包内的一个条目，来自 7z l -slt 的输出。</summary>
public sealed record ArchiveEntry(string Path, bool IsFolder, long? Size, bool? Encrypted);

/// <summary>列表命令的结果。</summary>
public sealed record ListResult(ArchiveResult Result, string? Type, IReadOnlyList<ArchiveEntry> Entries);

/// <summary>
/// 7-Zip 命令行调用。
/// 与旧版的区别：不经过 cmd，参数按 7-Zip 自己的规则拼接，文件名里的 % ^ &amp; 等字符不再被 shell 解释；
/// 密码不写入磁盘，只有含双引号这类命令行无法表达的密码才通过标准输入传递。
/// </summary>
public sealed class SevenZipClient
{
    private static readonly Regex ProgressRegex = new(@"(\d{1,3})%", RegexOptions.Compiled);

    public SevenZipClient(string exePath)
    {
        ExePath = exePath;
    }

    public string ExePath { get; }

    public bool IsAvailable => File.Exists(ExePath);

    public sealed record RunOutput(int ExitCode, string StdOut, string StdErr, bool Cancelled)
    {
        public string All => StdErr + "\n" + StdOut;
    }

    // ---------- 公开命令 ----------

    public async Task<ListResult> ListAsync(string archive, string password, string? codePage, CancellationToken ct)
    {
        var args = new List<string> { "l", "-slt", "-sccUTF-8", "-y" };
        AddCodePage(args, codePage);
        args.Add("--");
        args.Add(archive);
        var run = await RunAsync(args, password, null, ct).ConfigureAwait(false);
        var result = Classify(run, password, isExtract: false);
        if (!result.IsSuccess) return new ListResult(result, null, Array.Empty<ArchiveEntry>());
        var (type, entries) = ParseSlt(run.StdOut);
        return new ListResult(result, type, entries);
    }

    /// <summary>用 l 命令验证密码，适用于文件名加密的压缩包，只需解密文件头，速度快。</summary>
    public async Task<ArchiveResult> TestByListAsync(string archive, string password, string? codePage, CancellationToken ct)
    {
        var args = new List<string> { "l", "-sccUTF-8", "-y" };
        AddCodePage(args, codePage);
        args.Add("--");
        args.Add(archive);
        var run = await RunAsync(args, password, null, ct).ConfigureAwait(false);
        return Classify(run, password, isExtract: false);
    }

    /// <summary>用 t 命令测试，可只测试指定的内部文件以加快速度。</summary>
    public async Task<ArchiveResult> TestAsync(string archive, string password, string? innerPath, string? codePage,
        CancellationToken ct)
    {
        var args = new List<string> { "t", "-sccUTF-8", "-y" };
        AddCodePage(args, codePage);
        args.Add("--");
        args.Add(archive);
        if (!string.IsNullOrEmpty(innerPath)) args.Add(innerPath);
        var run = await RunAsync(args, password, null, ct).ConfigureAwait(false);
        return Classify(run, password, isExtract: false);
    }

    public async Task<ArchiveResult> ExtractAsync(string archive, string password, string outputDir, CoverMode cover,
        IEnumerable<string> excludeRules, string? codePage, Action<int>? progress, CancellationToken ct)
    {
        var args = new List<string>
        {
            "x", "-bsp1", "-bso1", "-bse1", "-sccUTF-8", "-y", CoverSwitch(cover),
            "-o" + outputDir.TrimEnd('\\', '/'),
        };
        AddCodePage(args, codePage);
        foreach (var rule in excludeRules.Where(r => !string.IsNullOrWhiteSpace(r)))
            args.Add("-xr!" + rule.Trim());
        args.Add("--");
        args.Add(archive);

        var lastProgress = -1;
        void OnSegment(string segment)
        {
            var m = ProgressRegex.Match(segment);
            if (!m.Success) return;
            var value = int.Parse(m.Groups[1].Value);
            if (value != lastProgress && value is >= 0 and <= 100)
            {
                lastProgress = value;
                progress?.Invoke(value);
            }
        }

        var run = await RunAsync(args, password, OnSegment, ct).ConfigureAwait(false);
        return Classify(run, password, isExtract: true);
    }

    public static string CoverSwitch(CoverMode mode) => mode switch
    {
        CoverMode.Skip => "-aos",
        CoverMode.RenameNew => "-aou",
        CoverMode.RenameOld => "-aot",
        _ => "-aoa",
    };

    private static void AddCodePage(List<string> args, string? codePage)
    {
        if (!string.IsNullOrEmpty(codePage)) args.Add("-mcp=" + codePage);
    }

    // ---------- 结果判定 ----------

    public static ArchiveResult Classify(RunOutput run, string password, bool isExtract)
    {
        if (run.Cancelled) return ArchiveResult.Fail(ResultKind.UserStopped);
        var all = run.All;
        switch (run.ExitCode)
        {
            case 0:
                // 部分特殊文件 7-Zip 返回 0 但实际什么都没解出
                if (isExtract && all.Contains("No files to process", StringComparison.Ordinal))
                    return ArchiveResult.Fail(ResultKind.UnknownError, "No files to process");
                return ArchiveResult.Success(password);
            case 1:
                return ArchiveResult.Fail(ResultKind.Warning, LastLines(all));
            case 2:
                if (all.Contains("Wrong password", StringComparison.OrdinalIgnoreCase))
                    return ArchiveResult.Fail(ResultKind.WrongPassword);
                if (all.Contains("Missing volume", StringComparison.OrdinalIgnoreCase))
                    return ArchiveResult.Fail(ResultKind.MissingVolume);
                if (all.Contains("open the file as", StringComparison.OrdinalIgnoreCase))
                    return ArchiveResult.Fail(ResultKind.WrongFiletype);
                return ArchiveResult.Fail(ResultKind.UnknownError, LastLines(all));
            case 7:
                return ArchiveResult.Fail(ResultKind.CommandError, LastLines(all));
            case 8:
                return ArchiveResult.Fail(ResultKind.NotEnoughMemory);
            case 255:
                return ArchiveResult.Fail(ResultKind.UserStopped);
            default:
                return ArchiveResult.Fail(ResultKind.UnknownError, $"返回码 {run.ExitCode}：{LastLines(all)}");
        }
    }

    private static string LastLines(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)
            .Where(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                        l.Contains("WARNING", StringComparison.OrdinalIgnoreCase) ||
                        l.StartsWith("Can", StringComparison.Ordinal))
            .Take(5).ToList();
        return string.Join(" | ", lines);
    }

    // ---------- 列表解析 ----------

    public static (string? Type, List<ArchiveEntry> Entries) ParseSlt(string stdout)
    {
        string? type = null;
        var entries = new List<ArchiveEntry>();
        var lines = stdout.Replace("\r", "").Split('\n');
        var i = 0;
        for (; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("Type = ", StringComparison.Ordinal) && type is null) type = lines[i][7..].Trim();
            if (lines[i].StartsWith("----------", StringComparison.Ordinal)) { i++; break; }
        }
        Dictionary<string, string>? block = null;
        void Flush()
        {
            if (block is null || !block.TryGetValue("Path", out var path)) { block = null; return; }
            var isFolder = block.TryGetValue("Folder", out var folder) ? folder == "+"
                : block.TryGetValue("Attributes", out var attr) && attr.StartsWith('D');
            long? size = block.TryGetValue("Size", out var s) && long.TryParse(s, out var n) ? n : null;
            bool? enc = block.TryGetValue("Encrypted", out var e) ? e == "+" : null;
            entries.Add(new ArchiveEntry(path, isFolder, size, enc));
            block = null;
        }
        for (; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) { Flush(); continue; }
            var idx = line.IndexOf(" = ", StringComparison.Ordinal);
            if (idx <= 0)
            {
                if (line.EndsWith(" =", StringComparison.Ordinal))
                {
                    block ??= new Dictionary<string, string>();
                    block[line[..^2]] = string.Empty;
                }
                continue;
            }
            block ??= new Dictionary<string, string>();
            block[line[..idx]] = line[(idx + 3)..];
        }
        Flush();
        return (type, entries);
    }

    // ---------- 进程调用 ----------

    /// <summary>在 Windows 上按 7-Zip 的解析规则拼接参数：含空白的参数整体加引号，参数内部不能含双引号。</summary>
    public static string BuildWindowsCommandLine(IEnumerable<string> args) =>
        string.Join(' ', args.Select(a => a.Length == 0 || a.Any(char.IsWhiteSpace) ? "\"" + a + "\"" : a));

    private static bool NeedsStdinPassword(string password) =>
        OperatingSystem.IsWindows() && password.Contains('"');

    public async Task<RunOutput> RunAsync(List<string> args, string? password, Action<string>? onSegment,
        CancellationToken ct)
    {
        var usesStdin = password is not null && NeedsStdinPassword(password);
        var finalArgs = new List<string>(args);
        // 密码参数必须放在 -- 之前。走标准输入时：
        // 解压、测试、列表命令不能带 -p，7-Zip 遇到加密内容时会自己从标准输入读取密码；
        // 带一个空的 -p 会被当成“密码为空”。只有压缩命令需要空的 -p 才会提示输入。
        string? passwordSwitch = password is null ? null
            : !usesStdin ? "-p" + password
            : finalArgs.Count > 0 && finalArgs[0] == "a" ? "-p" : null;
        if (passwordSwitch is not null)
        {
            var sep = finalArgs.IndexOf("--");
            finalArgs.Insert(sep < 0 ? finalArgs.Count : sep, passwordSwitch);
        }

        var psi = new ProcessStartInfo(ExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        if (OperatingSystem.IsWindows())
            psi.Arguments = BuildWindowsCommandLine(finalArgs);
        else
            foreach (var a in finalArgs) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        process.Start();
        // 关闭标准输入：需要输入时 7-Zip 会直接报错退出，而不是一直等待
        try
        {
            if (usesStdin)
            {
                // 只用 \n 换行，避免 \r 被当成密码的一部分；
                // 压缩命令会要求再输入一次确认，所以写两遍，解压和测试只读取第一行
                await process.StandardInput.WriteAsync(password + "\n" + password + "\n").ConfigureAwait(false);
            }
            process.StandardInput.Close();
        }
        catch (IOException) { }

        var stdoutTask = ReadStreamAsync(process.StandardOutput, onSegment);
        var stderrTask = ReadStreamAsync(process.StandardError, null);
        var cancelled = false;
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new RunOutput(process.ExitCode, stdout, stderr, cancelled);
    }

    /// <summary>逐字符读取输出，遇到回车、换行、退格就切分一段，保证进度能实时上报。</summary>
    private static async Task<string> ReadStreamAsync(StreamReader reader, Action<string>? onSegment)
    {
        var all = new StringBuilder();
        var segment = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            for (var k = 0; k < read; k++)
            {
                var c = buffer[k];
                if (c == '\b')
                {
                    if (segment.Length > 0) { onSegment?.Invoke(segment.ToString()); segment.Clear(); }
                    continue;
                }
                all.Append(c);
                if (c is '\r' or '\n')
                {
                    if (segment.Length > 0) { onSegment?.Invoke(segment.ToString()); segment.Clear(); }
                }
                else
                {
                    segment.Append(c);
                }
            }
        }
        if (segment.Length > 0) onSegment?.Invoke(segment.ToString());
        return all.ToString();
    }
}
