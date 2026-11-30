using System.Text;

namespace OnlyUnzip.Core;

/// <summary>
/// 安全读取旧版 password.pkl。
/// 旧版直接用 pickle.load 读取任何被拖入的文件，恶意文件可借此执行任意代码。
/// 这里自己解析 pickle 字节码，只还原字典、字符串、数字等数据，遇到类引用也只记录名字，绝不执行任何代码。
/// </summary>
public static class LegacyPickleReader
{
    /// <summary>pickle 里的类引用，只保存名字。</summary>
    private sealed record PyGlobal(string Module, string Name);

    /// <summary>由类构造出的对象。旧版密码本的类继承自 dict，数据以字典项的形式写入。</summary>
    private sealed class PyObject
    {
        public PyObject(PyGlobal type) { Type = type; }
        public PyGlobal Type { get; }
        public Dictionary<object, object?> Items { get; } = new();
        public object? State { get; set; }
    }

    private sealed class Mark { public static readonly Mark Instance = new(); }

    public static bool TryReadPasswords(string path, out List<PasswordEntry> entries)
    {
        entries = new List<PasswordEntry>();
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 2 || bytes[0] != 0x80) return false; // 只接受协议 2 以上
            var root = Load(bytes);
            entries = ToEntries(root);
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException
                                      or IndexOutOfRangeException or ArgumentException or InvalidCastException)
        {
            return false;
        }
    }

    private static List<PasswordEntry> ToEntries(object? root)
    {
        var dict = root switch
        {
            Dictionary<object, object?> d => d,
            PyObject o => o.Items,
            _ => throw new InvalidDataException("不是密码本格式"),
        };
        var list = new List<PasswordEntry>();
        foreach (var (key, value) in dict)
        {
            if (key is not string password || password.Length == 0) continue;
            var entry = new PasswordEntry { Password = password, UseCount = 0 };
            var info = value switch
            {
                PyObject o => o.Items,
                Dictionary<object, object?> d => d,
                _ => null,
            };
            if (info is not null)
            {
                if (info.TryGetValue("use_count", out var c)) entry.UseCount = (int)ToDouble(c);
                if (info.TryGetValue("add_time", out var a)) entry.AddTime = FromUnix(ToDouble(a));
                if (info.TryGetValue("last_use_time", out var l)) entry.LastUseTime = FromUnix(ToDouble(l));
            }
            list.Add(entry);
        }
        return list;
    }

    private static double ToDouble(object? v) => v switch
    {
        long l => l,
        int i => i,
        double d => d,
        bool b => b ? 1 : 0,
        _ => 0,
    };

    private static DateTime FromUnix(double seconds) =>
        seconds <= 0 ? DateTime.Now : DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)).LocalDateTime;

    private static object? Load(byte[] data)
    {
        var stack = new List<object?>();
        var memo = new Dictionary<long, object?>();
        var pos = 0;

        byte U8() => data[pos++];
        ushort U16() { var v = BitConverter.ToUInt16(data, pos); pos += 2; return v; }
        int I32() { var v = BitConverter.ToInt32(data, pos); pos += 4; return v; }
        uint U32() { var v = BitConverter.ToUInt32(data, pos); pos += 4; return v; }
        string Utf8(int len) { var s = Encoding.UTF8.GetString(data, pos, len); pos += len; return s; }
        string Line()
        {
            var start = pos;
            while (data[pos] != (byte)'\n') pos++;
            var s = Encoding.Latin1.GetString(data, start, pos - start);
            pos++;
            return s;
        }
        object? Pop() { var v = stack[^1]; stack.RemoveAt(stack.Count - 1); return v; }
        List<object?> PopMark()
        {
            var i = stack.FindLastIndex(x => ReferenceEquals(x, Mark.Instance));
            if (i < 0) throw new InvalidDataException("pickle 缺少标记");
            var items = stack.GetRange(i + 1, stack.Count - i - 1);
            stack.RemoveRange(i, stack.Count - i);
            return items;
        }
        void SetItems(object? target, List<object?> kv)
        {
            var dict = target switch
            {
                Dictionary<object, object?> d => d,
                PyObject o => o.Items,
                _ => throw new InvalidDataException("pickle 字典目标无效"),
            };
            for (var k = 0; k + 1 < kv.Count; k += 2) dict[kv[k] ?? "None"] = kv[k + 1];
        }
        object? Construct(object? cls) => cls is PyGlobal g ? new PyObject(g) : new Dictionary<object, object?>();

        while (pos < data.Length)
        {
            var op = U8();
            switch (op)
            {
                case 0x80: pos++; break; // PROTO
                case 0x95: pos += 8; break; // FRAME
                case (byte)'.': return stack.Count > 0 ? stack[^1] : null; // STOP
                case (byte)'}': stack.Add(new Dictionary<object, object?>()); break; // EMPTY_DICT
                case (byte)']': stack.Add(new List<object?>()); break; // EMPTY_LIST
                case (byte)')': stack.Add(Array.Empty<object?>()); break; // EMPTY_TUPLE
                case (byte)'(': stack.Add(Mark.Instance); break; // MARK
                case (byte)'N': stack.Add(null); break;
                case 0x88: stack.Add(true); break;
                case 0x89: stack.Add(false); break;
                case (byte)'K': stack.Add((long)U8()); break; // BININT1
                case (byte)'M': stack.Add((long)U16()); break; // BININT2
                case (byte)'J': stack.Add((long)I32()); break; // BININT
                case 0x8A: // LONG1
                {
                    var n = U8();
                    long v = 0;
                    for (var k = 0; k < n && k < 8; k++) v |= (long)data[pos + k] << (8 * k);
                    if (n is > 0 and < 8 && (data[pos + n - 1] & 0x80) != 0) v -= 1L << (8 * n);
                    pos += n;
                    stack.Add(v);
                    break;
                }
                case (byte)'G': // BINFLOAT，大端
                {
                    var b = data.AsSpan(pos, 8).ToArray();
                    pos += 8;
                    if (BitConverter.IsLittleEndian) Array.Reverse(b);
                    stack.Add(BitConverter.ToDouble(b, 0));
                    break;
                }
                case 0x8C: { var n = U8(); stack.Add(Utf8(n)); break; } // SHORT_BINUNICODE
                case (byte)'X': { var n = (int)U32(); stack.Add(Utf8(n)); break; } // BINUNICODE
                case 0x8D: { var n = (int)BitConverter.ToUInt64(data, pos); pos += 8; stack.Add(Utf8(n)); break; }
                case (byte)'U': { var n = U8(); stack.Add(Encoding.Latin1.GetString(data, pos, n)); pos += n; break; }
                case (byte)'T': { var n = (int)U32(); stack.Add(Encoding.Latin1.GetString(data, pos, n)); pos += n; break; }
                case (byte)'C': { var n = U8(); stack.Add(data.AsSpan(pos, n).ToArray()); pos += n; break; }
                case (byte)'B': { var n = (int)U32(); stack.Add(data.AsSpan(pos, n).ToArray()); pos += n; break; }
                case 0x94: memo[memo.Count] = stack[^1]; break; // MEMOIZE
                case (byte)'q': memo[U8()] = stack[^1]; break; // BINPUT
                case (byte)'r': memo[U32()] = stack[^1]; break; // LONG_BINPUT
                case (byte)'h': stack.Add(memo[U8()]); break; // BINGET
                case (byte)'j': stack.Add(memo[U32()]); break; // LONG_BINGET
                case (byte)'p': memo[long.Parse(Line())] = stack[^1]; break; // PUT
                case (byte)'g': stack.Add(memo[long.Parse(Line())]); break; // GET
                case (byte)'c': { var module = Line(); var name = Line(); stack.Add(new PyGlobal(module, name)); break; }
                case 0x93: // STACK_GLOBAL
                {
                    var name = Pop() as string ?? "";
                    var module = Pop() as string ?? "";
                    stack.Add(new PyGlobal(module, name));
                    break;
                }
                case 0x81: { Pop(); var cls = Pop(); stack.Add(Construct(cls)); break; } // NEWOBJ
                case 0x92: { Pop(); Pop(); var cls = Pop(); stack.Add(Construct(cls)); break; } // NEWOBJ_EX
                case (byte)'R': { Pop(); var cls = Pop(); stack.Add(Construct(cls)); break; } // REDUCE，不调用任何函数
                case (byte)'b': // BUILD
                {
                    var state = Pop();
                    if (stack[^1] is PyObject o) o.State = state;
                    break;
                }
                case (byte)'s': { var v = Pop(); var k = Pop(); SetItems(stack[^1], new List<object?> { k, v }); break; }
                case (byte)'u': { var kv = PopMark(); SetItems(stack[^1], kv); break; } // SETITEMS
                case (byte)'d': { var kv = PopMark(); var d = new Dictionary<object, object?>(); SetItems(d, kv); stack.Add(d); break; }
                case (byte)'a': { var v = Pop(); (stack[^1] as List<object?>)?.Add(v); break; }
                case (byte)'e': { var items = PopMark(); (stack[^1] as List<object?>)?.AddRange(items); break; }
                case (byte)'l': stack.Add(PopMark()); break;
                case (byte)'t': stack.Add(PopMark().ToArray()); break;
                case 0x85: stack.Add(new[] { Pop() }); break;
                case 0x86: { var b = Pop(); var a = Pop(); stack.Add(new[] { a, b }); break; }
                case 0x87: { var c = Pop(); var b = Pop(); var a = Pop(); stack.Add(new[] { a, b, c }); break; }
                case (byte)'0': Pop(); break;
                case (byte)'1': PopMark(); break;
                case (byte)'2': stack.Add(stack[^1]); break;
                case 0x8F: stack.Add(new HashSet<object>()); break; // EMPTY_SET
                case 0x90: { var items = PopMark(); if (stack[^1] is HashSet<object> set) foreach (var i in items) if (i is not null) set.Add(i); break; }
                default:
                    throw new InvalidDataException($"不支持的 pickle 指令 0x{op:X2}");
            }
        }
        throw new InvalidDataException("pickle 数据不完整");
    }
}
