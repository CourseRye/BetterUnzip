using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace OnlyUnzip.Core;

/// <summary>
/// 在本进程内调用 7z.dll 试密码和解压。
/// 与每次启动 7z.exe 相比：不用创建进程，压缩包只打开一次，之后每个密码只解一个最小的加密文件。
/// 支持 7z、zip、rar、rar5，包括分卷（.7z.001、.zip.001、.part1.rar、.z01）。
/// 其他格式、以及任何意外情况都交回 7z.exe 处理，结果不变。
/// </summary>
public static class SevenZipNative
{
    private static readonly ConcurrentDictionary<string, CreateObjectFn?> Loaded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>7z.exe 同目录下的 7z.dll；加载失败（例如不是 Windows、位数不符）时返回 null，调用方改用 7z.exe。</summary>
    private static CreateObjectFn? Load(string dllPath) => Loaded.GetOrAdd(dllPath, path =>
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return null;
        try
        {
            var lib = NativeLibrary.Load(path);
            var export = NativeLibrary.GetExport(lib, "CreateObject");
            return Marshal.GetDelegateForFunctionPointer<CreateObjectFn>(export);
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return null;
        }
    });

    public static string DllPathFor(string exePath) => Path.Combine(Path.GetDirectoryName(exePath) ?? string.Empty, "7z.dll");

    /// <summary>按文件开头判断能否在进程内处理，返回 7-Zip 的格式编号。</summary>
    private static Guid? FormatOf(ArchiveSource source)
    {
        Span<byte> head = stackalloc byte[8];
        int read;
        try
        {
            using var fs = new FileStream(source.First, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            read = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        head = head[..read];
        if (head.StartsWith(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C })) return SevenZ;
        if (head.StartsWith("Rar!\x1A\x07\x01\x00"u8)) return Format(0xCC);
        if (head.StartsWith("Rar!\x1A\x07\x00"u8)) return Format(0x03);
        if (head.StartsWith(new byte[] { 0x50, 0x4B, 0x03, 0x04 })) return Format(0x01);
        // .z01 式的 zip 分卷：首个文件是最后一卷 .zip，开头不是普通的 zip 文件头
        if (source.Files.Count > 1 && source.First.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return Format(0x01);
        return null;
    }

    private static readonly Guid SevenZ = Format(0x07);

    private static Guid Format(byte id) => new($"23170F69-40C1-278A-1000-000110{id:X2}0000");

    public static Task<ArchiveResult?> FindPasswordAsync(string exePath, string file, IReadOnlyList<string> candidates,
        Func<IReadOnlyList<string>, Func<string, CancellationToken, Task<ArchiveResult>>, CancellationToken, Task<ArchiveResult>> search,
        IProgressSink sink, CancellationToken ct) =>
        FindPasswordAsync(exePath, new[] { file }, candidates, search, sink, ct);

    /// <summary>
    /// 找出正确密码。返回 null 表示这个文件不适合在进程内处理，调用方应改用 7z.exe。
    /// 密码顺序与 7z.exe 的做法一致：按候选顺序，排在最前面的正确密码就是结果。
    /// </summary>
    /// <param name="files">压缩包的全部文件，分卷时第一个是首卷</param>
    public static async Task<ArchiveResult?> FindPasswordAsync(string exePath, IReadOnlyList<string> files, IReadOnlyList<string> candidates,
        Func<IReadOnlyList<string>, Func<string, CancellationToken, Task<ArchiveResult>>, CancellationToken, Task<ArchiveResult>> search,
        IProgressSink sink, CancellationToken ct)
    {
        var create = Load(DllPathFor(exePath));
        var source = new ArchiveSource(files);
        if (create is null || FormatOf(source) is not { } format) return null;

        // 7z：先用缓存的密钥快速排除错误密码
        var keyProbe = format == SevenZ ? source.ReadKeyProbe() : null;

        // 先不带密码打开：成功说明文件名没加密，可以读每个文件的加密标记
        NativeArchive? first;
        try
        {
            first = NativeArchive.Open(create, format, source, password: null, codePage: null, out var askedForPassword);
            if (first is null)
            {
                // 打开时要了密码：文件名也加密了，每个密码都要重新打开一次来验证
                if (!askedForPassword) return null;
                sink.Step("找密码");
                Task<ArchiveResult> OpenWith(string pw, CancellationToken token) =>
                    Task.Run(() => NativeArchive.CanOpenWith(create, format, source, pw), token);
                return keyProbe is not null
                    ? await SearchWithKeysAsync(keyProbe, candidates, OpenWith, sink, ct).ConfigureAwait(false)
                    : await search(candidates, OpenWith, ct).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (IsInteropFailure(e))
        {
            return null;
        }

        var pool = new ConcurrentBag<NativeArchive> { first! };
        try
        {
            var entries = first.ReadEntries();
            var encrypted = entries.Where(e => !e.IsFolder && e.Encrypted).ToList();
            if (encrypted.Count == 0) return ArchiveResult.Success(Constants.FakePassword);
            var target = encrypted.OrderBy(e => e.Size ?? long.MaxValue).First().Index;

            sink.Step("找密码");
            // 字典很大时少开几个解码器，避免内存暴涨
            var limit = MemoryLimitedParallelism(first.DictionarySize(target));
            using var gate = limit < int.MaxValue ? new SemaphoreSlim(limit) : null;
            // 同一个打开的压缩包不能多线程同时用：每个并行任务取一个，不够再打开新的
            Task<ArchiveResult> TestWith(string pw, CancellationToken token) => Task.Run(async () =>
            {
                if (gate is not null) await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!pool.TryTake(out var archive))
                        archive = NativeArchive.Open(create, format, source, null, null, out _)
                                  ?? throw new InvalidOperationException("压缩包无法再次打开");
                    try { return archive.Test(target, pw, token); }
                    finally { pool.Add(archive); }
                }
                finally { gate?.Release(); }
            }, token);
            return keyProbe is not null
                ? await SearchWithKeysAsync(keyProbe, candidates, TestWith, sink, ct).ConfigureAwait(false)
                : await search(candidates, TestWith, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (IsInteropFailure(e))
        {
            return null;
        }
        finally
        {
            while (pool.TryTake(out var a)) a.Dispose();
        }
    }

    /// <summary>
    /// 7z 专用：按候选顺序一批一批地预检，算过的密钥直接取缓存，没算过的多线程一起算。
    /// 只有通过预检的密码才交给 7z.dll 正式验证；第一个验证通过的就是结果，与逐个试的顺序一致。
    /// </summary>
    private static async Task<ArchiveResult> SearchWithKeysAsync(SevenZipKeyProbe probe, IReadOnlyList<string> candidates,
        Func<string, CancellationToken, Task<ArchiveResult>> verify, IProgressSink sink, CancellationToken ct)
    {
        var cache = SevenZipKeyCache.Shared;
        var n = candidates.Count;
        var batch = Math.Max(16, Environment.ProcessorCount * 4);
        try
        {
            for (var start = 0; start < n; start += batch)
            {
                if (ct.IsCancellationRequested) return ArchiveResult.Fail(ResultKind.UserStopped);
                var end = Math.Min(n, start + batch);
                sink.PasswordProgress(start + 1, n, candidates[start]);
                var pass = new bool[end - start];
                try
                {
                    await Task.Run(() => Parallel.For(start, end,
                        new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount },
                        i => pass[i - start] = probe.MayMatch(cache.GetKey(candidates[i], probe.Cycles, probe.Salt))), ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return ArchiveResult.Fail(ResultKind.UserStopped);
                }
                // 通过预检的少数密码一起交给 7z.dll 验证，再按原来的顺序取第一个
                var passed = Enumerable.Range(start, end - start).Where(i => pass[i - start]).ToList();
                if (passed.Count == 0) continue;
                sink.PasswordProgress(passed[0] + 1, n, candidates[passed[0]]);
                using var gate = new SemaphoreSlim(Math.Max(2, Environment.ProcessorCount));
                var checks = passed.Select(async i =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try { return await verify(candidates[i], ct).ConfigureAwait(false); }
                    finally { gate.Release(); }
                }).ToList();
                ArchiveResult[] results;
                try { results = await Task.WhenAll(checks).ConfigureAwait(false); }
                catch (OperationCanceledException) { return ArchiveResult.Fail(ResultKind.UserStopped); }
                for (var k = 0; k < passed.Count; k++)
                {
                    var r = results[k];
                    if (r.Kind == ResultKind.WrongPassword) continue;
                    return r.IsSuccess ? ArchiveResult.Success(candidates[passed[k]]) : r;
                }
            }
            return ct.IsCancellationRequested ? ArchiveResult.Fail(ResultKind.UserStopped) : ArchiveResult.Fail(ResultKind.WrongPassword);
        }
        finally
        {
            cache.Save();
        }
    }

    /// <summary>
    /// 在进程内解压到 outputDir。返回 null 表示这个压缩包不适合在进程内处理，调用方应改用 7z.exe；
    /// 这时 outputDir 里不会留下任何东西。
    /// </summary>
    /// <param name="nestedArchives">不为空时，填入解出的文件中本身是压缩包的那些（解压时顺便判断，不再读一遍文件）</param>
    public static Task<ArchiveResult?> ExtractAsync(string exePath, IReadOnlyList<string> files, string password, string outputDir,
        IReadOnlyList<string> excludeRules, string? codePage, Action<int>? progress, CancellationToken ct,
        List<string>? nestedArchives = null)
    {
        var create = Load(DllPathFor(exePath));
        var source = new ArchiveSource(files);
        if (create is null || FormatOf(source) is not { } format) return Task.FromResult<ArchiveResult?>(null);
        return Task.Run<ArchiveResult?>(() =>
        {
            try
            {
                using var archive = NativeArchive.Open(create, format, source, password, codePage, out _);
                if (archive is null) return null;
                return archive.ExtractAll(outputDir, password, excludeRules, progress, ct, nestedArchives);
            }
            catch (Exception e) when (IsInteropFailure(e))
            {
                try { if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true); }
                catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
                return null;
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// 从 7-Zip 的方法说明里读出解码字典大小，例如 "LZMA2:24 7zAES:19" 是 2^24，"v5:32m" 是 32 MB。
    /// 读不出时返回 null。
    /// </summary>
    public static long? ParseDictionarySize(string? method)
    {
        if (string.IsNullOrEmpty(method)) return null;
        long? best = null;
        void Take(long v) { if (v > 0 && (best is null || v > best)) best = v; }
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(method,
                     @"(?i)(?<=^|[:\s])(\d+)([kmg])(?=$|[:\s])"))
        {
            if (!long.TryParse(m.Groups[1].Value, out var n) || n > 1 << 20) continue;
            Take(n << (char.ToLowerInvariant(m.Groups[2].Value[0]) switch { 'k' => 10, 'm' => 20, _ => 30 }));
        }
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(method,
                     @"(?i)\b(?:LZMA2?:|mem)(\d+)(?=$|[:\s])"))
        {
            if (int.TryParse(m.Groups[1].Value, out var n) && n is > 0 and <= 40) Take(1L << n);
        }
        return best;
    }

    /// <summary>
    /// 并行试密码时，每个任务各自有一个解码器，各占一份字典。字典很大时（例如 1 GB 的 rar5）减少并行数，
    /// 让所有解码器加起来不超过约 1 GB（内存少的电脑是物理内存的 1/8）。字典大小未知时不限制。
    /// </summary>
    public static int MemoryLimitedParallelism(long? dictionarySize)
    {
        if (dictionarySize is not { } dict || dict <= 0) return int.MaxValue;
        var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (total <= 0) total = 8L << 30;
        var budget = Math.Min(1L << 30, total / 8);
        return (int)Math.Clamp(budget / (dict + (16L << 20)), 1, int.MaxValue);
    }

    private static bool IsInteropFailure(Exception e) =>
        e is COMException or InvalidCastException or InvalidOperationException or SEHException or MarshalDirectiveException;

    /// <summary>压缩包里的路径变成安全的各级名字（供测试检查）。</summary>
    public static IReadOnlyList<string> SafePathParts(string path) => NativeArchive.SafeParts(path);
}

/// <summary>一个压缩包的全部文件：单个文件，或按顺序排好的分卷，第一个是首卷。</summary>
internal sealed class ArchiveSource
{
    public ArchiveSource(IReadOnlyList<string> files) => Files = files;

    public IReadOnlyList<string> Files { get; }
    public string First => Files[0];

    /// <summary>.7z.001、.zip.001 这类直接切开的分卷：把各卷首尾相接当成一个文件读。</summary>
    public bool IsNumberedSplit => Files.Count > 1 &&
                                   System.Text.RegularExpressions.Regex.IsMatch(First, @"\.\d{3,}$");

    public Stream OpenRead() => IsNumberedSplit
        ? new ConcatStream(Files)
        : new FileStream(First, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);

    public SevenZipKeyProbe? ReadKeyProbe()
    {
        try
        {
            using var s = OpenRead();
            return SevenZipKeyProbe.TryRead(s);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>把多个文件首尾相接，当成一个只读文件。</summary>
internal sealed class ConcatStream : Stream
{
    private readonly FileStream[] _parts;
    private readonly long[] _starts;
    private long _pos;

    public ConcatStream(IReadOnlyList<string> files)
    {
        _parts = new FileStream[files.Count];
        _starts = new long[files.Count + 1];
        try
        {
            for (var i = 0; i < files.Count; i++)
            {
                _parts[i] = new FileStream(files[i], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                _starts[i + 1] = _starts[i] + _parts[i].Length;
            }
        }
        catch
        {
            Dispose(true);
            throw;
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _starts[^1];
    public override long Position { get => _pos; set => _pos = value; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var total = 0;
        while (buffer.Length > 0 && _pos < Length)
        {
            var i = Array.FindLastIndex(_starts, _starts.Length - 1, s => s <= _pos);
            if (i >= _parts.Length) break;
            var part = _parts[i];
            part.Position = _pos - _starts[i];
            var n = part.Read(buffer[..(int)Math.Min(buffer.Length, _starts[i + 1] - _pos)]);
            if (n == 0) break;
            _pos += n;
            total += n;
            buffer = buffer[n..];
        }
        return total;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        _pos = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _pos + offset,
            _ => Length + offset,
        };
        if (_pos < 0) throw new IOException("位置不能小于 0");
        return _pos;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var p in _parts) p?.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>7z.dll 导出的 CreateObject。</summary>
[UnmanagedFunctionPointer(CallingConvention.StdCall)]
internal delegate int CreateObjectFn(ref Guid clsid, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? outObject);

/// <summary>压缩包内的一项，只取试密码需要的信息。</summary>
internal sealed record NativeEntry(uint Index, bool IsFolder, long? Size, bool Encrypted);

/// <summary>一个打开的压缩包。不是线程安全的，同一时间只能由一个线程使用。</summary>
internal sealed class NativeArchive : IDisposable
{
    private const int S_OK = HResult.S_OK;
    private const uint kpidPath = 3, kpidIsDir = 6, kpidSize = 7, kpidAttrib = 9, kpidMTime = 12, kpidEncrypted = 15,
        kpidDictionarySize = 18, kpidMethod = 22;
    private const int kOK = 0, kUnsupportedMethod = 1, kDataError = 2, kCrcError = 3, kUnavailable = 4,
        kUnexpectedEnd = 5, kDataAfterEnd = 6, kIsNotArc = 7, kHeadersError = 8, kWrongPassword = 9;

    private static readonly Guid IidInArchive = new("23170F69-40C1-278A-0000-000600600000");

    private readonly IInArchive _archive;
    private readonly InStream _stream;
    private readonly OpenCallback _callback;

    private NativeArchive(IInArchive archive, InStream stream, OpenCallback callback)
    {
        _archive = archive;
        _stream = stream;
        _callback = callback;
    }

    /// <summary>打开压缩包；打不开时返回 null，askedForPassword 说明打开时是否要过密码。</summary>
    /// <param name="codePage">zip 文件名的代码页，例如 "936"；为空时由 7-Zip 自己判断</param>
    internal static NativeArchive? Open(CreateObjectFn create, Guid format, ArchiveSource source, string? password,
        string? codePage, out bool askedForPassword)
    {
        var archive = CreateArchive(create, format);
        if (!string.IsNullOrEmpty(codePage) && uint.TryParse(codePage, out var cp)) SetCodePage(archive, cp);
        // .001 式分卷接成一个流；.part1.rar、.z01 式分卷由 7-Zip 通过回调按名字要后面的卷
        var stream = new InStream(source.OpenRead());
        var callback = new OpenCallback(password, source.First);
        var maxStart = Marshal.AllocHGlobal(sizeof(ulong));
        int hr;
        try
        {
            Marshal.WriteInt64(maxStart, 1 << 23);
            hr = archive.Open(stream, maxStart, callback);
        }
        finally
        {
            Marshal.FreeHGlobal(maxStart);
        }
        askedForPassword = callback.Asked;
        if (hr == S_OK) return new NativeArchive(archive, stream, callback);
        try { archive.Close(); } catch (COMException) { }
        Marshal.FinalReleaseComObject(archive);
        stream.Dispose();
        callback.Dispose();
        return null;
    }

    /// <summary>zip 文件名的代码页，与 7z.exe 的 -mcp 相同。</summary>
    private static void SetCodePage(IInArchive archive, uint codePage)
    {
        if (archive is not ISetProperties setter) return;
        var name = Marshal.StringToHGlobalUni("cp");
        var names = Marshal.AllocHGlobal(IntPtr.Size);
        var value = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariant>());
        try
        {
            Marshal.WriteIntPtr(names, name);
            Marshal.StructureToPtr(new PropVariant { vt = 19, u64 = codePage }, value, false);
            setter.SetProperties(names, value, 1);
        }
        finally
        {
            Marshal.FreeHGlobal(value);
            Marshal.FreeHGlobal(names);
            Marshal.FreeHGlobal(name);
        }
    }

    /// <summary>文件名加密的压缩包：能用这个密码打开就是对的。</summary>
    internal static ArchiveResult CanOpenWith(CreateObjectFn create, Guid format, ArchiveSource source, string password)
    {
        using var archive = Open(create, format, source, password, null, out _);
        return archive is not null ? ArchiveResult.Success(password) : ArchiveResult.Fail(ResultKind.WrongPassword);
    }

    private static IInArchive CreateArchive(CreateObjectFn create, Guid clsid)
    {
        var iid = IidInArchive;
        var hr = create(ref clsid, ref iid, out var obj);
        if (hr != S_OK || obj is not IInArchive archive) throw new COMException("7z.dll 无法创建压缩包对象", hr);
        return archive;
    }

    public List<NativeEntry> ReadEntries()
    {
        Check(_archive.GetNumberOfItems(out var count));
        var list = new List<NativeEntry>((int)count);
        for (uint i = 0; i < count; i++)
        {
            var isDir = ReadBool(i, kpidIsDir);
            var size = ReadULong(i, kpidSize);
            var encrypted = ReadBool(i, kpidEncrypted);
            list.Add(new NativeEntry(i, isDir, size is null ? null : (long)size.Value, encrypted));
        }
        return list;
    }

    /// <summary>解码这一项需要的字典大小；不知道时返回 null。</summary>
    public long? DictionarySize(uint index)
    {
        if (ReadULong(index, kpidDictionarySize) is { } d and > 0) return (long)d;
        return SevenZipNative.ParseDictionarySize(ReadString(index, kpidMethod));
    }

    /// <summary>用这个密码测试一个加密文件。与 7z.exe 一致：加密文件解出错就视为密码不对。</summary>
    public ArchiveResult Test(uint index, string password, CancellationToken ct)
    {
        var callback = new ExtractCallback(password, ct);
        var hr = _archive.Extract(new[] { index }, 1, 1, callback);
        if (ct.IsCancellationRequested) return ArchiveResult.Fail(ResultKind.UserStopped);
        if (hr == S_OK && callback.Result == kOK) return ArchiveResult.Success(password);
        if (callback.Result == kUnsupportedMethod)
            return ArchiveResult.Fail(ResultKind.UnknownError, "7-Zip 不支持这个压缩包的压缩或加密方式");
        return ArchiveResult.Fail(ResultKind.WrongPassword);
    }

    /// <summary>
    /// 解压全部文件到 outputDir。与 7z.exe x -aou 一致：重名的自动编号；
    /// 路径里的 ..、盘符等会被去掉，不会写到 outputDir 外面。
    /// </summary>
    public ArchiveResult ExtractAll(string outputDir, string password, IReadOnlyList<string> excludeRules,
        Action<int>? progress, CancellationToken ct, List<string>? nestedArchives = null)
    {
        // 解压到全新的空文件夹时，磁盘上有什么完全由我们自己写入，重名判断不必再去查磁盘
        var fresh = !Directory.Exists(outputDir) || !Directory.EnumerateFileSystemEntries(outputDir).Any();
        Directory.CreateDirectory(outputDir);
        Check(_archive.GetNumberOfItems(out var count));
        var exclude = excludeRules.Where(r => !string.IsNullOrWhiteSpace(r)).Select(WildcardRegex).ToList();
        var items = new ExtractItem[count];
        var indices = new List<uint>();
        for (uint i = 0; i < count; i++)
        {
            var path = ReadString(i, kpidPath) ?? string.Empty;
            var parts = SafeParts(path);
            if (parts.Count == 0) parts.Add("未命名" + (i + 1));
            var item = new ExtractItem(string.Join('\\', parts), ReadBool(i, kpidIsDir), ReadUInt(i, kpidAttrib),
                ReadFileTime(i, kpidMTime), ReadBool(i, kpidEncrypted));
            items[i] = item;
            // 与 -xr! 相同：规则不含路径时，任何一层的名字匹配都排除（排除文件夹就连同里面的内容）
            if (exclude.Any(rx => parts.Any(rx.IsMatch) || rx.IsMatch(item.Path))) continue;
            indices.Add(i);
        }
        if (indices.Count == 0) return ArchiveResult.Success(password);

        var callback = new ExtractToFolderCallback(outputDir, items, password, progress, ct, fresh);
        int hr;
        try
        {
            hr = _archive.Extract(indices.ToArray(), (uint)indices.Count, 0, callback);
        }
        finally
        {
            callback.CloseCurrent();
        }
        callback.ApplyFolderTimes();
        nestedArchives?.AddRange(callback.NestedArchives);
        if (ct.IsCancellationRequested || hr == HResult.E_ABORT && callback.IoError is null)
            return ArchiveResult.Fail(ResultKind.UserStopped);
        if (callback.IoError is { } io) return ArchiveResult.Fail(ResultKind.UnknownError, io);
        if (callback.FirstError is { } err)
        {
            var encrypted = items[err.Index].Encrypted;
            return err.Code switch
            {
                kWrongPassword => ArchiveResult.Fail(ResultKind.WrongPassword),
                kDataError or kCrcError when encrypted => ArchiveResult.Fail(ResultKind.WrongPassword),
                kUnsupportedMethod => ArchiveResult.Fail(ResultKind.UnknownError, "7-Zip 不支持这个压缩包的压缩或加密方式"),
                kUnavailable => ArchiveResult.Fail(ResultKind.MissingVolume),
                kDataAfterEnd => ArchiveResult.Fail(ResultKind.Warning, "压缩包末尾有多余的数据"),
                kUnexpectedEnd => ArchiveResult.Fail(ResultKind.UnknownError, "压缩包不完整"),
                kCrcError => ArchiveResult.Fail(ResultKind.UnknownError, "CRC 校验失败：" + items[err.Index].Path),
                kDataError => ArchiveResult.Fail(ResultKind.UnknownError, "数据错误：" + items[err.Index].Path),
                kIsNotArc or kHeadersError => ArchiveResult.Fail(ResultKind.UnknownError, "压缩包头部损坏"),
                _ => ArchiveResult.Fail(ResultKind.UnknownError, $"解压出错（{err.Code}）：{items[err.Index].Path}"),
            };
        }
        if (hr != S_OK) return ArchiveResult.Fail(ResultKind.UnknownError, $"7z.dll 返回 0x{hr:X8}");
        return ArchiveResult.Success(password);
    }

    private static System.Text.RegularExpressions.Regex WildcardRegex(string rule)
    {
        var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(rule.Trim().Replace('/', '\\'))
            .Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return new System.Text.RegularExpressions.Regex(pattern,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>把压缩包里的路径拆成安全的各级名字：去掉盘符、开头的斜杠、. 和 ..，替换 Windows 不允许的字符。</summary>
    internal static List<string> SafeParts(string path)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(new[] { ':', '*', '?', '"', '<', '>', '|' }).ToHashSet();
        var result = new List<string>();
        foreach (var raw in path.Split('/', '\\'))
        {
            if (raw.Length == 0 || raw == "." || raw == "..") continue;
            var chars = raw.Select(c => c < 32 || invalid.Contains(c) ? '_' : c).ToArray();
            var name = new string(chars).TrimEnd(' ', '.');
            if (name.Length == 0) name = "_";
            var stem = name.Split('.')[0];
            if (Reserved.Contains(stem)) name = "_" + name;
            result.Add(name);
        }
        return result;
    }

    private string? ReadString(uint index, uint prop)
    {
        var v = new PropVariant();
        try
        {
            return _archive.GetProperty(index, prop, ref v) == S_OK && v.vt == 8 ? Marshal.PtrToStringBSTR(v.pointer) : null;
        }
        finally { PropVariant.Clear(ref v); }
    }

    private uint? ReadUInt(uint index, uint prop)
    {
        var v = ReadULong(index, prop);
        return v is null ? null : (uint)(v.Value & 0xFFFFFFFF);
    }

    private DateTime? ReadFileTime(uint index, uint prop)
    {
        var v = new PropVariant();
        try
        {
            if (_archive.GetProperty(index, prop, ref v) != S_OK || v.vt != 64 || v.u64 == 0) return null;
            return DateTime.FromFileTimeUtc((long)v.u64);
        }
        catch (ArgumentOutOfRangeException) { return null; }
        finally { PropVariant.Clear(ref v); }
    }

    private bool ReadBool(uint index, uint prop)
    {
        var v = new PropVariant();
        try
        {
            return _archive.GetProperty(index, prop, ref v) == S_OK && v.vt == 11 && v.boolVal != 0;
        }
        finally { PropVariant.Clear(ref v); }
    }

    private ulong? ReadULong(uint index, uint prop)
    {
        var v = new PropVariant();
        try
        {
            if (_archive.GetProperty(index, prop, ref v) != S_OK) return null;
            return v.vt switch
            {
                21 => v.u64,            // VT_UI8
                19 => v.u64 & 0xFFFFFFFF, // VT_UI4
                _ => null,
            };
        }
        finally { PropVariant.Clear(ref v); }
    }

    private static void Check(int hr)
    {
        if (hr != S_OK) throw new COMException("7z.dll 调用失败", hr);
    }

    public void Dispose()
    {
        try { _archive.Close(); } catch (COMException) { }
        Marshal.FinalReleaseComObject(_archive);
        _stream.Dispose();
        _callback.Dispose();
    }
}

/// <summary>解压时每个条目需要的信息。</summary>
internal sealed record ExtractItem(string Path, bool IsDir, uint? Attributes, DateTime? Modified, bool Encrypted);

// ---------- 回调：7-Zip 通过它们读文件、要密码、报告结果 ----------

internal static class HResult
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_ABORT = unchecked((int)0x80004004);
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int E_INVALIDARG = unchecked((int)0x80070057);
}

/// <summary>
/// 打开时的回调：文件名加密时 7-Zip 会通过它要密码；
/// .part1.rar、.z01 这类分卷，7-Zip 通过它按名字要后面的卷。
/// </summary>
[ComVisible(true)]
internal sealed class OpenCallback : IArchiveOpenCallback, ICryptoGetTextPassword, IArchiveOpenVolumeCallback, IDisposable
{
    private const uint kpidName = 4;
    private readonly string? _password;
    private readonly string _first;
    private readonly List<InStream> _volumes = new();

    public OpenCallback(string? password, string firstFile)
    {
        _password = password;
        _first = firstFile;
    }

    public bool Asked { get; private set; }

    public int SetTotal(IntPtr files, IntPtr bytes) => HResult.S_OK;
    public int SetCompleted(IntPtr files, IntPtr bytes) => HResult.S_OK;

    /// <summary>7-Zip 问首卷的文件名，用来推算后面各卷的名字。</summary>
    public int GetProperty(uint propId, IntPtr value)
    {
        if (propId == kpidName && value != IntPtr.Zero)
        {
            Marshal.WriteInt16(value, 8); // VT_BSTR
            Marshal.WriteIntPtr(value, 8, Marshal.StringToBSTR(Path.GetFileName(_first)));
        }
        return HResult.S_OK;
    }

    public int GetStream(string name, IntPtr inStream)
    {
        if (inStream != IntPtr.Zero) Marshal.WriteIntPtr(inStream, IntPtr.Zero);
        var path = Path.IsPathRooted(name) ? name : Path.Combine(Path.GetDirectoryName(_first) ?? string.Empty, name);
        if (!File.Exists(path)) return HResult.S_FALSE;
        try
        {
            var stream = new InStream(new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess));
            lock (_volumes) _volumes.Add(stream);
            Marshal.WriteIntPtr(inStream, Marshal.GetComInterfaceForObject(stream, typeof(IInStream)));
            return HResult.S_OK;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return HResult.S_FALSE;
        }
    }

    public void Dispose()
    {
        lock (_volumes)
        {
            foreach (var v in _volumes) v.Dispose();
            _volumes.Clear();
        }
    }

    public int CryptoGetTextPassword(out string password)
    {
        Asked = true;
        password = _password ?? string.Empty;
        return _password is null ? HResult.E_ABORT : HResult.S_OK;
    }
}

/// <summary>测试时的回调：不写出任何文件，只记录结果；停止时让 7-Zip 中断。</summary>
[ComVisible(true)]
internal sealed class ExtractCallback : IArchiveExtractCallback, ICryptoGetTextPassword
{
    private readonly string _password;
    private readonly CancellationToken _ct;
    public ExtractCallback(string password, CancellationToken ct)
    {
        _password = password;
        _ct = ct;
    }
    public int Result { get; private set; } = -1;

    public int SetTotal(ulong total) => HResult.S_OK;
    public int SetCompleted(IntPtr completeValue) => _ct.IsCancellationRequested ? HResult.E_ABORT : HResult.S_OK;

    public int GetStream(uint index, IntPtr outStream, int askExtractMode)
    {
        // 测试模式不需要输出流，7-Zip 仍会完整解码并校验
        if (outStream != IntPtr.Zero) Marshal.WriteIntPtr(outStream, IntPtr.Zero);
        return _ct.IsCancellationRequested ? HResult.E_ABORT : HResult.S_OK;
    }

    public int PrepareOperation(int askExtractMode) => HResult.S_OK;

    public int SetOperationResult(int opRes)
    {
        Result = opRes;
        return HResult.S_OK;
    }

    public int CryptoGetTextPassword(out string password)
    {
        password = _password;
        return HResult.S_OK;
    }
}

/// <summary>解压时的回调：7-Zip 每解一个文件要一个输出流，解完报告结果。</summary>
[ComVisible(true)]
internal sealed class ExtractToFolderCallback : IArchiveExtractCallback, ICryptoGetTextPassword
{
    private readonly string _root;
    private readonly ExtractItem[] _items;
    private readonly string _password;
    private readonly Action<int>? _progress;
    private readonly CancellationToken _ct;
    private readonly List<(string Path, DateTime Time)> _folders = new();
    private readonly bool _fresh;
    /// <summary>已经建好的文件夹、已经写出的文件。全新文件夹里重名只会和它们冲突，不用逐个查磁盘。</summary>
    private readonly HashSet<string> _dirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _nested = new();
    private bool _currentIsArchiveByName;
    private OutStream? _current;
    private string? _currentPath;
    private uint _currentIndex;
    private ulong _total;
    private int _lastPercent = -1;

    public ExtractToFolderCallback(string root, ExtractItem[] items, string password, Action<int>? progress, CancellationToken ct,
        bool fresh = false)
    {
        _root = Path.GetFullPath(root);
        _fresh = fresh;
        _dirs.Add(_root);
        _items = items;
        _password = password;
        _progress = progress;
        _ct = ct;
    }

    public (uint Index, int Code)? FirstError { get; private set; }

    /// <summary>解出的文件中，按名字或文件开头判断本身是压缩包的那些，供递归解压使用。</summary>
    public IReadOnlyList<string> NestedArchives => _nested;
    public string? IoError { get; private set; }

    public int SetTotal(ulong total)
    {
        _total = total;
        return HResult.S_OK;
    }

    public int SetCompleted(IntPtr completeValue)
    {
        if (completeValue != IntPtr.Zero && _total > 0)
        {
            var done = (ulong)Marshal.ReadInt64(completeValue);
            var percent = (int)Math.Min(100, done * 100 / _total);
            if (percent != _lastPercent)
            {
                _lastPercent = percent;
                _progress?.Invoke(percent);
            }
        }
        return _ct.IsCancellationRequested ? HResult.E_ABORT : HResult.S_OK;
    }

    public int GetStream(uint index, IntPtr outStream, int askExtractMode)
    {
        if (outStream != IntPtr.Zero) Marshal.WriteIntPtr(outStream, IntPtr.Zero);
        if (_ct.IsCancellationRequested) return HResult.E_ABORT;
        if (askExtractMode != 0 || index >= _items.Length) return HResult.S_OK;
        var item = _items[index];
        var full = Path.GetFullPath(Path.Combine(_root, item.Path));
        // 再确认一次不会写到目标文件夹外面
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return HResult.S_OK;
        try
        {
            if (item.IsDir)
            {
                EnsureDirectory(full);
                if (item.Modified is { } t) _folders.Add((full, t));
                return HResult.S_OK;
            }
            EnsureDirectory(Path.GetDirectoryName(full)!);
            if (!_fresh || _files.Contains(full) || _dirs.Contains(full)) full = FreeName(full);
            _files.Add(full);
            // 递归解压用：扩展名就是压缩包的直接记下；其余的看写出的头几百字节，docx 这类一律不算
            var name = Path.GetFileName(full);
            var excluded = ArchiveNaming.IsExcluded(name);
            _currentIsArchiveByName = !excluded && ArchiveNaming.IsArchiveByName(name);
            _current = new OutStream(full, sniff: !excluded && !_currentIsArchiveByName);
            _currentPath = full;
            _currentIndex = index;
            Marshal.WriteIntPtr(outStream, Marshal.GetComInterfaceForObject(_current, typeof(ISequentialOutStream)));
            return HResult.S_OK;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            IoError ??= $"无法写入 {item.Path}：{e.Message}";
            return HResult.E_ABORT;
        }
    }

    /// <summary>每个文件夹只建一次，并记下它的各级上层，之后同一文件夹里的文件不再调用系统。</summary>
    private void EnsureDirectory(string dir)
    {
        if (_dirs.Contains(dir)) return;
        Directory.CreateDirectory(dir);
        for (var d = dir; d is not null && d.Length > _root.Length && _dirs.Add(d); d = Path.GetDirectoryName(d)) { }
    }

    /// <summary>与 7z.exe -aou 相同：已有同名文件时改成 名字_1.扩展名。</summary>
    private string FreeName(string path)
    {
        bool Taken(string p) => _files.Contains(p) || _dirs.Contains(p) || File.Exists(p) || Directory.Exists(p);
        if (!Taken(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!Taken(candidate)) return candidate;
        }
    }

    public int PrepareOperation(int askExtractMode) => HResult.S_OK;

    public int SetOperationResult(int opRes)
    {
        var index = _currentIndex;
        var path = _currentPath;
        if (opRes == 0 && _current is { Error: null } current && path is not null)
        {
            var item = _items[index];
            // 关闭前直接通过已打开的文件设置时间和属性，不用关掉后再打开一次（也少触发一次杀毒扫描）
            current.Finish(item.Modified, item.Attributes is { } a ? (FileAttributes)(a & 0x7) : 0);
            if (_currentIsArchiveByName || current.LooksLikeArchive) _nested.Add(path);
        }
        CloseCurrent();
        if (opRes != 0) FirstError ??= (index, opRes);
        return HResult.S_OK;
    }

    public void CloseCurrent()
    {
        if (_current is { } c)
        {
            if (c.Error is { } e) IoError ??= $"无法写入 {_currentPath}：{e.Message}";
            c.Dispose();
        }
        _current = null;
        _currentPath = null;
    }

    public void ApplyFolderTimes()
    {
        foreach (var (path, time) in _folders)
        {
            try { Directory.SetLastWriteTimeUtc(path, time); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }

    public int CryptoGetTextPassword(out string password)
    {
        password = _password;
        return HResult.S_OK;
    }
}

/// <summary>7-Zip 解出的数据写进文件。</summary>
[ComVisible(true)]
internal sealed class OutStream : ISequentialOutStream, IDisposable
{
    private const int HeadSize = 512;
    private readonly FileStream _fs;
    private readonly byte[] _buffer = new byte[1 << 16];
    /// <summary>需要判断是不是压缩包时，留下文件开头的字节。</summary>
    private readonly byte[]? _head;
    private int _headLength;

    public OutStream(string path, bool sniff = false)
    {
        _fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
        if (sniff) _head = new byte[HeadSize];
    }

    public Exception? Error { get; private set; }

    /// <summary>写出的内容开头是压缩包的格式标记。</summary>
    public bool LooksLikeArchive =>
        _head is not null && ArchiveSignature.Detect(_head.AsSpan(0, _headLength)) != ArchiveSignature.Format.None;

    /// <summary>写完后设置修改时间和属性（只读、隐藏、系统），失败不影响解压结果。</summary>
    public void Finish(DateTime? modifiedUtc, FileAttributes extra)
    {
        try
        {
            _fs.Flush();
            var handle = _fs.SafeFileHandle;
            if (modifiedUtc is { } t) File.SetLastWriteTimeUtc(handle, t);
            if (extra != 0) File.SetAttributes(handle, File.GetAttributes(handle) | extra);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException) { }
    }

    public int Write(IntPtr data, uint size, IntPtr processedSize)
    {
        var done = 0;
        try
        {
            while (done < size)
            {
                var n = (int)Math.Min(_buffer.Length, size - done);
                Marshal.Copy(data + done, _buffer, 0, n);
                if (_head is not null && _headLength < HeadSize)
                {
                    var keep = Math.Min(n, HeadSize - _headLength);
                    Buffer.BlockCopy(_buffer, 0, _head, _headLength, keep);
                    _headLength += keep;
                }
                _fs.Write(_buffer, 0, n);
                done += n;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Error = e;
            if (processedSize != IntPtr.Zero) Marshal.WriteInt32(processedSize, done);
            return HResult.E_FAIL;
        }
        if (processedSize != IntPtr.Zero) Marshal.WriteInt32(processedSize, done);
        return HResult.S_OK;
    }

    public void Dispose() => _fs.Dispose();
}

/// <summary>把文件交给 7-Zip 读取。</summary>
[ComVisible(true)]
internal sealed class InStream : IInStream, IDisposable
{
    private readonly Stream _fs;
    private readonly byte[] _buffer = new byte[1 << 16];

    public InStream(Stream stream) => _fs = stream;

    public int Read(IntPtr data, uint size, IntPtr processedSize)
    {
        var total = 0;
        try
        {
            while (total < size)
            {
                var n = _fs.Read(_buffer, 0, (int)Math.Min(_buffer.Length, size - total));
                if (n == 0) break;
                Marshal.Copy(_buffer, 0, data + total, n);
                total += n;
            }
        }
        catch (IOException)
        {
            if (processedSize != IntPtr.Zero) Marshal.WriteInt32(processedSize, total);
            return HResult.E_FAIL;
        }
        if (processedSize != IntPtr.Zero) Marshal.WriteInt32(processedSize, total);
        return HResult.S_OK;
    }

    public int Seek(long offset, uint seekOrigin, IntPtr newPosition)
    {
        try
        {
            var pos = _fs.Seek(offset, (SeekOrigin)seekOrigin);
            if (newPosition != IntPtr.Zero) Marshal.WriteInt64(newPosition, pos);
            return HResult.S_OK;
        }
        catch (Exception e) when (e is IOException or ArgumentException)
        {
            return HResult.E_INVALIDARG;
        }
    }

    public void Dispose() => _fs.Dispose();
}

// ---------- 7-Zip 的 COM 接口，只声明用到的方法，顺序必须与 7-Zip 一致 ----------

[StructLayout(LayoutKind.Explicit, Size = 24)]
public struct PropVariant
{
    [FieldOffset(0)] public ushort vt;
    [FieldOffset(8)] public short boolVal;
    [FieldOffset(8)] public ulong u64;
    [FieldOffset(8)] public IntPtr pointer;

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    public static void Clear(ref PropVariant v)
    {
        if (v.vt != 0 && OperatingSystem.IsWindows()) PropVariantClear(ref v);
    }
}

[ComImport, Guid("23170F69-40C1-278A-0000-000300030000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IInStream
{
    [PreserveSig] int Read(IntPtr data, uint size, IntPtr processedSize);
    [PreserveSig] int Seek(long offset, uint seekOrigin, IntPtr newPosition);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000300020000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ISequentialOutStream
{
    [PreserveSig] int Write(IntPtr data, uint size, IntPtr processedSize);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600300000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IArchiveOpenVolumeCallback
{
    [PreserveSig] int GetProperty(uint propId, IntPtr value);
    [PreserveSig] int GetStream([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr inStream);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600030000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ISetProperties
{
    [PreserveSig] int SetProperties(IntPtr names, IntPtr values, uint numProps);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000500100000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ICryptoGetTextPassword
{
    [PreserveSig] int CryptoGetTextPassword([MarshalAs(UnmanagedType.BStr)] out string password);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600100000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IArchiveOpenCallback
{
    [PreserveSig] int SetTotal(IntPtr files, IntPtr bytes);
    [PreserveSig] int SetCompleted(IntPtr files, IntPtr bytes);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600200000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IArchiveExtractCallback
{
    // 继承自 IProgress
    [PreserveSig] int SetTotal(ulong total);
    [PreserveSig] int SetCompleted(IntPtr completeValue);
    // 自身的方法
    [PreserveSig] int GetStream(uint index, IntPtr outStream, int askExtractMode);
    [PreserveSig] int PrepareOperation(int askExtractMode);
    [PreserveSig] int SetOperationResult(int opRes);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600600000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IInArchive
{
    [PreserveSig] int Open(IInStream stream, IntPtr maxCheckStartPosition, IArchiveOpenCallback openCallback);
    [PreserveSig] int Close();
    [PreserveSig] int GetNumberOfItems(out uint numItems);
    [PreserveSig] int GetProperty(uint index, uint propId, ref PropVariant value);
    [PreserveSig] int Extract([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] uint[] indices, uint numItems,
        int testMode, IArchiveExtractCallback extractCallback);
}
