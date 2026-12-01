using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace OnlyUnzip.Core;

/// <summary>
/// 在本进程内调用 7z.dll 试密码。
/// 与每个密码启动一次 7z.exe 相比：不用创建进程，压缩包只打开一次，之后每个密码只解一个最小的加密文件。
/// 只处理单个文件的 7z、zip、rar、rar5；分卷和其他格式、以及任何意外情况都交回 7z.exe 处理，结果不变。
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
    private static Guid? FormatOf(string file)
    {
        Span<byte> head = stackalloc byte[8];
        int read;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            read = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        head = head[..read];
        if (head.StartsWith(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C })) return Format(0x07);
        if (head.StartsWith("Rar!\x1A\x07\x01\x00"u8)) return Format(0xCC);
        if (head.StartsWith("Rar!\x1A\x07\x00"u8)) return Format(0x03);
        if (head.StartsWith(new byte[] { 0x50, 0x4B, 0x03, 0x04 })) return Format(0x01);
        return null;
    }

    private static Guid Format(byte id) => new($"23170F69-40C1-278A-1000-000110{id:X2}0000");

    /// <summary>
    /// 找出正确密码。返回 null 表示这个文件不适合在进程内处理，调用方应改用 7z.exe。
    /// 密码顺序与 7z.exe 的做法一致：按候选顺序，排在最前面的正确密码就是结果。
    /// </summary>
    public static async Task<ArchiveResult?> FindPasswordAsync(string exePath, string file, IReadOnlyList<string> candidates,
        Func<IReadOnlyList<string>, Func<string, CancellationToken, Task<ArchiveResult>>, CancellationToken, Task<ArchiveResult>> search,
        IProgressSink sink, CancellationToken ct)
    {
        var create = Load(DllPathFor(exePath));
        if (create is null || FormatOf(file) is not { } format) return null;

        // 先不带密码打开：成功说明文件名没加密，可以读每个文件的加密标记
        NativeArchive? first;
        try
        {
            first = NativeArchive.Open(create, format, file, password: null, out var askedForPassword);
            if (first is null)
            {
                // 打开时要了密码：文件名也加密了，每个密码都要重新打开一次来验证
                if (!askedForPassword) return null;
                sink.Step("找密码");
                return await search(candidates, (pw, token) => Task.Run(() => NativeArchive.CanOpenWith(create, format, file, pw), token), ct)
                    .ConfigureAwait(false);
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
            // 同一个打开的压缩包不能多线程同时用：每个并行任务取一个，不够再打开新的
            return await search(candidates, (pw, token) => Task.Run(() =>
            {
                if (!pool.TryTake(out var archive))
                    archive = NativeArchive.Open(create, format, file, null, out _)
                              ?? throw new InvalidOperationException("压缩包无法再次打开");
                try { return archive.Test(target, pw, token); }
                finally { pool.Add(archive); }
            }, token), ct).ConfigureAwait(false);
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

    private static bool IsInteropFailure(Exception e) =>
        e is COMException or InvalidCastException or InvalidOperationException or SEHException or MarshalDirectiveException;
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
    private const uint kpidIsDir = 6, kpidSize = 7, kpidEncrypted = 15;
    private const int kOK = 0, kUnsupportedMethod = 1;

    private static readonly Guid IidInArchive = new("23170F69-40C1-278A-0000-000600600000");

    private readonly IInArchive _archive;
    private readonly InStream _stream;

    private NativeArchive(IInArchive archive, InStream stream)
    {
        _archive = archive;
        _stream = stream;
    }

    /// <summary>打开压缩包；打不开时返回 null，askedForPassword 说明打开时是否要过密码。</summary>
    public static NativeArchive? Open(CreateObjectFn create, Guid format, string file, string? password, out bool askedForPassword)
    {
        var archive = CreateArchive(create, format);
        var stream = new InStream(file);
        var callback = new OpenCallback(password);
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
        if (hr == S_OK) return new NativeArchive(archive, stream);
        try { archive.Close(); } catch (COMException) { }
        Marshal.FinalReleaseComObject(archive);
        stream.Dispose();
        return null;
    }

    /// <summary>文件名加密的压缩包：能用这个密码打开就是对的。</summary>
    public static ArchiveResult CanOpenWith(CreateObjectFn create, Guid format, string file, string password)
    {
        using var archive = Open(create, format, file, password, out _);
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
    }
}

// ---------- 回调：7-Zip 通过它们读文件、要密码、报告结果 ----------

internal static class HResult
{
    public const int S_OK = 0;
    public const int E_ABORT = unchecked((int)0x80004004);
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int E_INVALIDARG = unchecked((int)0x80070057);
}

/// <summary>打开时的回调：文件名加密时 7-Zip 会通过它要密码。</summary>
[ComVisible(true)]
internal sealed class OpenCallback : IArchiveOpenCallback, ICryptoGetTextPassword
{
    private readonly string? _password;
    public OpenCallback(string? password) => _password = password;
    public bool Asked { get; private set; }

    public int SetTotal(IntPtr files, IntPtr bytes) => HResult.S_OK;
    public int SetCompleted(IntPtr files, IntPtr bytes) => HResult.S_OK;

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

/// <summary>把文件交给 7-Zip 读取。</summary>
[ComVisible(true)]
internal sealed class InStream : IInStream, IDisposable
{
    private readonly FileStream _fs;
    private readonly byte[] _buffer = new byte[1 << 16];

    public InStream(string path)
    {
        _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16,
            FileOptions.RandomAccess);
    }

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
