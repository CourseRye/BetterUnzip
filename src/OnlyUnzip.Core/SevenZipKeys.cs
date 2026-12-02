using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace OnlyUnzip.Core;

/// <summary>
/// 7z 加密的密码预检。
/// 7z 用“密码 + 盐”反复做 2^19 次 SHA-256 得到密钥，每试一个密码约 7 毫秒，这是 7z 慢的根本原因。
/// 7-Zip 默认不加盐，所以同一个密码在所有 7z 压缩包里得到的密钥都一样：算一次存起来，以后直接用。
/// 有了密钥，只需解密加密数据的第一个 16 字节，看开头是否像 LZMA/LZMA2 数据，就能排除绝大多数错误密码，
/// 每个密码只要几微秒。通过预检的少数密码再交给 7z.dll 正式验证，所以结果和以前完全一致。
/// </summary>
public sealed class SevenZipKeyProbe
{
    /// <summary>解密后的数据交给谁：LZMA、LZMA2，或者直接就是 7z 头部（只加密、不压缩的小头部）。</summary>
    private enum NextCoder { Lzma, Lzma2, Header }

    private readonly NextCoder _next;
    private readonly byte[] _iv;
    private readonly byte[] _firstBlock;
    private readonly ulong _unpackSize;

    private SevenZipKeyProbe(int cycles, byte[] salt, byte[] iv, byte[] firstBlock, NextCoder next, ulong unpackSize)
    {
        Cycles = cycles;
        Salt = salt;
        _iv = iv;
        _firstBlock = firstBlock;
        _next = next;
        _unpackSize = unpackSize;
    }

    /// <summary>读不出预检参数的原因，用于排查。</summary>
    public static string? LastFailure { get; private set; }

    public int Cycles { get; }
    public byte[] Salt { get; }

    /// <summary>
    /// 这个密钥可能是对的。返回 false 时一定不对；返回 true 时还需正式验证。
    /// 只检查解密后第一个字节等少数几个必然成立的条件，不会把对的密码排除掉。
    /// </summary>
    public bool MayMatch(byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var plain = aes.DecryptCbc(_firstBlock, _iv, PaddingMode.None);
        var b = plain[0];
        switch (_next)
        {
            case NextCoder.Lzma:
                return b == 0; // LZMA 数据的第一个字节总是 0
            case NextCoder.Header:
                return b == 0x01 && plain[1] is >= 0x02 and <= 0x05; // 头部以 kHeader 开始，后面是属性、数据或文件信息
        }
        // LZMA2 的第一块必须重置字典：0 是空数据，1 是不压缩的块，0xE0 起是带属性的 LZMA 块；
        // 块里写的解压后大小不会超过整段数据的大小
        if (b == 0) return _unpackSize == 0;
        if (b == 1) return (ulong)((plain[1] << 8) | plain[2]) + 1 <= _unpackSize;
        if (b < 0xE0) return false;
        var chunk = (ulong)(((b & 0x1F) << 16) | (plain[1] << 8) | plain[2]) + 1;
        var props = plain[5];
        return chunk <= _unpackSize && props < 225 && props % 9 + props / 9 % 5 <= 4;
    }

    /// <summary>读取 7z 文件开头和头部，找到第一段加密数据；不是这类 7z、或任何地方读不懂时返回 null。</summary>
    public static SevenZipKeyProbe? TryRead(Stream s)
    {
        try
        {
            LastFailure = null;
            var probe = Read(s);
            if (probe is null) LastFailure ??= "不是加密的 LZMA/LZMA2 数据";
            return probe;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or EndOfStreamException
                                      or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            LastFailure = e.GetType().Name + "：" + e.Message + " " + e.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
            return null;
        }
    }

    private static readonly byte[] Signature = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C };

    private static SevenZipKeyProbe? Read(Stream s)
    {
        var start = ReadAt(s, 0, 32);
        if (!start.AsSpan(0, 6).SequenceEqual(Signature)) return null;
        var nextOffset = BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(12));
        var nextSize = BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(20));
        var nextCrc = BinaryPrimitives.ReadUInt32LittleEndian(start.AsSpan(28));
        if (nextSize <= 0 || nextSize > 64 << 20 || nextOffset < 0) return null;
        var header = ReadAt(s, 32 + nextOffset, (int)nextSize);
        if (Crc32.Compute(header) != nextCrc) return null;

        var r = new Reader(header);
        var id = r.Byte();
        if (id == 0x17)
        {
            // 压缩（可能也加密）过的头部
            var info = ReadStreamsInfo(r);
            if (info.Folders.Count == 0) return null;
            var aes = FindProbe(s, info, 0, isHeader: true);
            if (aes is not null) return aes;
            if (info.Folders[0].Coders.Any(c => c.Id.AsSpan().SequenceEqual(AesId)))
            {
                LastFailure = "头部加密方式不认识：" + string.Join(" + ", info.Folders[0].Coders.Select(c => Convert.ToHexString(c.Id)));
                return null;
            }
            header = DecodeHeader(s, info);
            r = new Reader(header);
            id = r.Byte();
        }
        if (id != 0x01) return null;
        while (true)
        {
            id = r.Byte();
            switch (id)
            {
                case 0x02: // 压缩包属性
                    while (r.Byte() != 0) r.Skip(r.Number());
                    continue;
                case 0x04: // 主数据
                    var info = ReadStreamsInfo(r);
                    for (var i = 0; i < info.Folders.Count; i++)
                        if (FindProbe(s, info, i) is { } probe) return probe;
                    return null;
                default:
                    return null;
            }
        }
    }

    private static byte[] ReadAt(Stream s, long offset, int count)
    {
        if (offset < 0 || offset + count > s.Length) throw new InvalidDataException();
        s.Seek(offset, SeekOrigin.Begin);
        var buf = new byte[count];
        s.ReadExactly(buf);
        return buf;
    }

    // ---------- 7z 头部结构 ----------

    private sealed class Coder
    {
        public byte[] Id = Array.Empty<byte>();
        public int NumIn = 1, NumOut = 1;
        public byte[] Props = Array.Empty<byte>();
    }

    private sealed class Folder
    {
        public readonly List<Coder> Coders = new();
        public readonly List<(int In, int Out)> Bind = new();
        public readonly List<int> Packed = new();
        public readonly List<ulong> UnpackSizes = new();
        public uint? Crc;
        public int TotalOut => Coders.Sum(c => c.NumOut);
    }

    private sealed class StreamsInfo
    {
        public ulong PackPos;
        public readonly List<ulong> PackSizes = new();
        public readonly List<Folder> Folders = new();
    }

    private static StreamsInfo ReadStreamsInfo(Reader r)
    {
        var info = new StreamsInfo();
        while (true)
        {
            var id = r.Byte();
            if (id == 0x00 || id == 0x08) return info; // 后面的子流信息用不到
            if (id == 0x06)
            {
                info.PackPos = r.Number();
                var n = (int)r.Number();
                while (true)
                {
                    var t = r.Byte();
                    if (t == 0) break;
                    if (t == 0x09) for (var i = 0; i < n; i++) info.PackSizes.Add(r.Number());
                    else if (t == 0x0A) ReadDigests(r, n);
                    else r.Skip(r.Number());
                }
            }
            else if (id == 0x07)
            {
                if (r.Byte() != 0x0B) throw new InvalidDataException();
                var n = (int)r.Number();
                if (r.Byte() != 0) throw new InvalidDataException(); // 外部数据，不支持
                for (var i = 0; i < n; i++) info.Folders.Add(ReadFolder(r));
                if (r.Byte() != 0x0C) throw new InvalidDataException();
                foreach (var f in info.Folders)
                    for (var i = 0; i < f.TotalOut; i++) f.UnpackSizes.Add(r.Number());
                while (true)
                {
                    var t = r.Byte();
                    if (t == 0) break;
                    if (t == 0x0A)
                    {
                        var crcs = ReadDigests(r, n);
                        for (var i = 0; i < n; i++) info.Folders[i].Crc = crcs[i];
                    }
                    else r.Skip(r.Number());
                }
            }
            else throw new InvalidDataException();
        }
    }

    private static uint?[] ReadDigests(Reader r, int n)
    {
        var defined = new bool[n];
        if (r.Byte() != 0) Array.Fill(defined, true);
        else
        {
            byte mask = 0, b = 0;
            for (var i = 0; i < n; i++)
            {
                if (mask == 0) { b = r.Byte(); mask = 0x80; }
                defined[i] = (b & mask) != 0;
                mask >>= 1;
            }
        }
        var result = new uint?[n];
        for (var i = 0; i < n; i++) if (defined[i]) result[i] = r.UInt32();
        return result;
    }

    private static Folder ReadFolder(Reader r)
    {
        var f = new Folder();
        var numCoders = (int)r.Number();
        for (var i = 0; i < numCoders; i++)
        {
            var flag = r.Byte();
            if ((flag & 0x80) != 0) throw new InvalidDataException();
            var c = new Coder { Id = r.Bytes(flag & 0x0F) };
            if ((flag & 0x10) != 0)
            {
                c.NumIn = (int)r.Number();
                c.NumOut = (int)r.Number();
            }
            if ((flag & 0x20) != 0) c.Props = r.Bytes((int)r.Number());
            f.Coders.Add(c);
        }
        var totalIn = f.Coders.Sum(c => c.NumIn);
        for (var i = 0; i < f.TotalOut - 1; i++) f.Bind.Add(((int)r.Number(), (int)r.Number()));
        var numPacked = totalIn - f.Bind.Count;
        if (numPacked == 1)
        {
            for (var i = 0; i < totalIn; i++)
                if (f.Bind.All(b => b.In != i)) { f.Packed.Add(i); break; }
        }
        else for (var i = 0; i < numPacked; i++) f.Packed.Add((int)r.Number());
        return f;
    }

    private static readonly byte[] AesId = { 0x06, 0xF1, 0x07, 0x01 };
    private static readonly byte[] LzmaId = { 0x03, 0x01, 0x01 };
    private static readonly byte[] Lzma2Id = { 0x21 };

    /// <summary>第 index 段数据如果是“AES → LZMA/LZMA2”，读出解密需要的参数和第一个加密块。</summary>
    private static SevenZipKeyProbe? FindProbe(Stream s, StreamsInfo info, int index, bool isHeader = false)
    {
        var f = info.Folders[index];
        int inStart = 0, outStart = 0;
        for (var c = 0; c < f.Coders.Count; c++)
        {
            var coder = f.Coders[c];
            if (coder.Id.AsSpan().SequenceEqual(AesId) && coder.NumIn == 1 && coder.NumOut == 1)
            {
                var packedSlot = f.Packed.IndexOf(inStart);
                if (packedSlot < 0) return null;
                var bind = f.Bind.FindIndex(b => b.Out == outStart);
                NextCoder kind;
                ulong unpack;
                if (bind < 0)
                {
                    // AES 的输出就是最终结果：只有头部可以这样检查
                    if (!isHeader) return null;
                    kind = NextCoder.Header;
                    unpack = f.UnpackSizes[outStart];
                }
                else
                {
                    var (next, nextOut) = CoderOfIn(f, f.Bind[bind].In);
                    if (next.Id.AsSpan().SequenceEqual(LzmaId)) kind = NextCoder.Lzma;
                    else if (next.Id.AsSpan().SequenceEqual(Lzma2Id)) kind = NextCoder.Lzma2;
                    else return null;
                    unpack = f.UnpackSizes[nextOut];
                }

                if (!ParseAesProps(coder.Props, out var cycles, out var salt, out var iv)) return null;
                var stream = info.Folders.Take(index).Sum(x => x.Packed.Count) + packedSlot;
                if (stream >= info.PackSizes.Count || info.PackSizes[stream] < 16) return null;
                var offset = 32 + (long)info.PackPos;
                for (var i = 0; i < stream; i++) offset += (long)info.PackSizes[i];
                return new SevenZipKeyProbe(cycles, salt, iv, ReadAt(s, offset, 16), kind, unpack);
            }
            inStart += coder.NumIn;
            outStart += coder.NumOut;
        }
        return null;
    }

    /// <summary>某个输入流属于哪个编码器，以及这个编码器第一个输出流的编号。</summary>
    private static (Coder Coder, int FirstOut) CoderOfIn(Folder f, int inIndex)
    {
        int start = 0, outStart = 0;
        foreach (var c in f.Coders)
        {
            if (inIndex < start + c.NumIn) return (c, outStart);
            start += c.NumIn;
            outStart += c.NumOut;
        }
        throw new InvalidDataException();
    }

    private static bool ParseAesProps(byte[] p, out int cycles, out byte[] salt, out byte[] iv)
    {
        cycles = 0;
        salt = Array.Empty<byte>();
        iv = new byte[16];
        if (p.Length < 1) return false;
        var b0 = p[0];
        cycles = b0 & 0x3F;
        if (cycles > 30 && cycles != 0x3F) return false;
        if ((b0 & 0xC0) == 0) return true;
        if (p.Length < 2) return false;
        var b1 = p[1];
        var saltSize = ((b0 >> 7) & 1) + (b1 >> 4);
        var ivSize = ((b0 >> 6) & 1) + (b1 & 0x0F);
        if (2 + saltSize + ivSize > p.Length || ivSize > 16) return false;
        salt = p.AsSpan(2, saltSize).ToArray();
        p.AsSpan(2 + saltSize, ivSize).CopyTo(iv);
        return true;
    }

    /// <summary>只压缩、没加密的头部：用 LZMA 解开，并核对 CRC。</summary>
    private static byte[] DecodeHeader(Stream s, StreamsInfo info)
    {
        var f = info.Folders[0];
        if (f.Coders.Count != 1 || !f.Coders[0].Id.AsSpan().SequenceEqual(LzmaId) || info.PackSizes.Count < 1)
            throw new InvalidDataException();
        var packed = ReadAt(s, 32 + (long)info.PackPos, checked((int)info.PackSizes[0]));
        var size = checked((int)f.UnpackSizes[0]);
        if (size > 64 << 20) throw new InvalidDataException();
        var header = Lzma.Decode(f.Coders[0].Props, packed, size);
        if (f.Crc is { } crc && Crc32.Compute(header) != crc) throw new InvalidDataException();
        return header;
    }

    private sealed class Reader
    {
        private readonly byte[] _b;
        private int _p;
        public Reader(byte[] b) => _b = b;

        public byte Byte() => _p < _b.Length ? _b[_p++] : throw new InvalidDataException();

        public byte[] Bytes(int n)
        {
            if (n < 0 || _p + n > _b.Length) throw new InvalidDataException();
            var r = _b.AsSpan(_p, n).ToArray();
            _p += n;
            return r;
        }

        public void Skip(ulong n)
        {
            if (n > (ulong)(_b.Length - _p)) throw new InvalidDataException();
            _p += (int)n;
        }

        public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(4));

        /// <summary>7z 的变长整数：第一个字节的高位有几个 1，后面就跟几个字节。</summary>
        public ulong Number()
        {
            var first = Byte();
            byte mask = 0x80;
            ulong value = 0;
            for (var i = 0; i < 8; i++)
            {
                if ((first & mask) == 0)
                {
                    var high = (ulong)(first & (mask - 1));
                    return value | (high << (8 * i));
                }
                value |= (ulong)Byte() << (8 * i);
                mask >>= 1;
            }
            return value;
        }
    }
}

/// <summary>
/// 7z 的密钥：同一个密码、同样的盐和轮数，密钥永远一样。算过的存在内存和数据文件夹里，以后直接用。
/// 文件里存的是密钥本身，和密码本一样只放在本机的 data 文件夹。
/// </summary>
public sealed class SevenZipKeyCache
{
    public static SevenZipKeyCache Shared { get; } = new();

    private readonly ConcurrentDictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _unsaved = new();
    private readonly object _fileLock = new();
    private string? _file;

    /// <summary>密钥保存在这个文件；读入已有的密钥。</summary>
    public void UseFile(string path)
    {
        _file = path;
        try
        {
            if (!File.Exists(path)) return;
            foreach (var line in File.ReadLines(path))
            {
                var tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                try
                {
                    var id = Encoding.UTF8.GetString(Convert.FromBase64String(line[..tab]));
                    var key = Convert.FromHexString(line[(tab + 1)..]);
                    if (key.Length == 32) _keys.TryAdd(id, key);
                }
                catch (FormatException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public int Count => _keys.Count;

    public bool Contains(string password, int cycles, byte[] salt) => _keys.ContainsKey(Id(password, cycles, salt));

    public byte[] GetKey(string password, int cycles, byte[] salt)
    {
        var id = Id(password, cycles, salt);
        if (_keys.TryGetValue(id, out var key)) return key;
        key = Derive(password, cycles, salt);
        if (_keys.TryAdd(id, key)) _unsaved.Enqueue(id);
        return key;
    }

    /// <summary>把新算出的密钥追加到文件。</summary>
    public void Save()
    {
        if (_file is null || _unsaved.IsEmpty) return;
        lock (_fileLock)
        {
            var sb = new StringBuilder();
            while (_unsaved.TryDequeue(out var id))
                if (_keys.TryGetValue(id, out var key))
                    sb.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(id))).Append('\t')
                        .Append(Convert.ToHexString(key)).Append('\n');
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.AppendAllText(_file, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string Id(string password, int cycles, byte[] salt) =>
        cycles + ":" + Convert.ToHexString(salt) + ":" + password;

    /// <summary>
    /// 与 7-Zip 相同的密钥派生：SHA-256(盐 + UTF-16 密码 + 8 字节计数器) 重复 2^cycles 次。
    /// 把很多轮拼进一个缓冲区一次送进去，速度和 7-Zip 自己的实现相当。
    /// </summary>
    public static byte[] Derive(string password, int cycles, byte[] salt)
    {
        var pw = Encoding.Unicode.GetBytes(password);
        if (cycles == 0x3F)
        {
            var raw = new byte[32];
            var n = 0;
            foreach (var b in salt.Concat(pw))
            {
                if (n == raw.Length) break;
                raw[n++] = b;
            }
            return raw;
        }
        var unit = salt.Length + pw.Length + 8;
        var rounds = 1L << cycles;
        var perBatch = Math.Max(1, (1 << 16) / unit);
        var buf = new byte[perBatch * unit];
        for (var j = 0; j < perBatch; j++)
        {
            salt.CopyTo(buf, j * unit);
            pw.CopyTo(buf, j * unit + salt.Length);
        }
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long done = 0; done < rounds;)
        {
            var count = (int)Math.Min(perBatch, rounds - done);
            for (var j = 0; j < count; j++)
                BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(j * unit + unit - 8, 8), done + j);
            sha.AppendData(buf, 0, count * unit);
            done += count;
        }
        return sha.GetHashAndReset();
    }
}

/// <summary>标准 CRC-32，7z 头部用它校验。</summary>
internal static class Crc32
{
    private static readonly uint[] Table = Enumerable.Range(0, 256).Select(i =>
    {
        var c = (uint)i;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFF;
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}

/// <summary>最小的 LZMA 解码器，只用来解开 7z 的压缩头部（几 KB 到几 MB），按 LZMA SDK 的算法实现。</summary>
internal static class Lzma
{
    public static byte[] Decode(byte[] props, byte[] input, int outSize)
    {
        if (props.Length < 5 || props[0] >= 225) throw new InvalidDataException();
        int d = props[0];
        var lc = d % 9;
        d /= 9;
        var lp = d % 5;
        var pb = d / 5;

        var rc = new RangeDecoder(input);
        var output = new byte[outSize];
        const int states = 12;
        var isMatch = Probs(states << 4);
        var isRep = Probs(states);
        var isRepG0 = Probs(states);
        var isRepG1 = Probs(states);
        var isRepG2 = Probs(states);
        var isRep0Long = Probs(states << 4);
        var posSlot = Probs(4 << 6);
        var posDecoders = Probs(128 - 14);
        var align = Probs(16);
        var len = new LenDecoder();
        var repLen = new LenDecoder();
        var literal = Probs(0x300 << (lc + lp));

        uint rep0 = 0, rep1 = 0, rep2 = 0, rep3 = 0;
        int state = 0, pos = 0;
        byte prev = 0;
        int pbMask = (1 << pb) - 1, lpMask = (1 << lp) - 1;

        while (pos < outSize)
        {
            var posState = pos & pbMask;
            if (rc.Bit(isMatch, (state << 4) + posState) == 0)
            {
                var baseIdx = 0x300 * (((pos & lpMask) << lc) + (prev >> (8 - lc)));
                var sym = 1;
                if (state >= 7)
                {
                    int matchByte = output[pos - (int)rep0 - 1];
                    do
                    {
                        var matchBit = (matchByte >> 7) & 1;
                        matchByte <<= 1;
                        var bit = rc.Bit(literal, baseIdx + ((1 + matchBit) << 8) + sym);
                        sym = (sym << 1) | bit;
                        if (matchBit != bit) break;
                    } while (sym < 0x100);
                }
                while (sym < 0x100) sym = (sym << 1) | rc.Bit(literal, baseIdx + sym);
                prev = (byte)sym;
                output[pos++] = prev;
                state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
                continue;
            }

            int length;
            if (rc.Bit(isRep, state) != 0)
            {
                if (pos == 0) throw new InvalidDataException();
                if (rc.Bit(isRepG0, state) == 0)
                {
                    if (rc.Bit(isRep0Long, (state << 4) + posState) == 0)
                    {
                        state = state < 7 ? 9 : 11;
                        prev = output[pos - (int)rep0 - 1];
                        output[pos++] = prev;
                        continue;
                    }
                }
                else
                {
                    uint dist;
                    if (rc.Bit(isRepG1, state) == 0) dist = rep1;
                    else
                    {
                        if (rc.Bit(isRepG2, state) == 0) dist = rep2;
                        else
                        {
                            dist = rep3;
                            rep3 = rep2;
                        }
                        rep2 = rep1;
                    }
                    rep1 = rep0;
                    rep0 = dist;
                }
                length = repLen.Decode(rc, posState);
                state = state < 7 ? 8 : 11;
            }
            else
            {
                rep3 = rep2;
                rep2 = rep1;
                rep1 = rep0;
                length = len.Decode(rc, posState);
                state = state < 7 ? 7 : 10;
                var slot = rc.BitTree(posSlot, Math.Min(length, 3) << 6, 6);
                if (slot < 4) rep0 = (uint)slot;
                else
                {
                    var direct = (slot >> 1) - 1;
                    var dist = (uint)((2 | (slot & 1)) << direct);
                    if (slot < 14) dist += (uint)rc.ReverseBitTree(posDecoders, (int)dist - slot - 1, direct);
                    else
                    {
                        dist += rc.Direct(direct - 4) << 4;
                        dist += (uint)rc.ReverseBitTree(align, 0, 4);
                    }
                    rep0 = dist;
                }
                if (rep0 == 0xFFFFFFFF) break; // 结束标记
            }

            length += 2;
            if (rep0 >= pos) throw new InvalidDataException();
            for (var i = 0; i < length && pos < outSize; i++, pos++) output[pos] = output[pos - (int)rep0 - 1];
            prev = output[pos - 1];
        }
        if (pos != outSize) throw new InvalidDataException();
        return output;
    }

    private static ushort[] Probs(int n)
    {
        var a = new ushort[n];
        Array.Fill(a, (ushort)1024);
        return a;
    }

    private sealed class LenDecoder
    {
        private readonly ushort[] _choice = Probs(2);
        private readonly ushort[] _low = Probs(16 << 3);
        private readonly ushort[] _mid = Probs(16 << 3);
        private readonly ushort[] _high = Probs(256);

        public int Decode(RangeDecoder rc, int posState)
        {
            if (rc.Bit(_choice, 0) == 0) return rc.BitTree(_low, posState << 3, 3);
            if (rc.Bit(_choice, 1) == 0) return 8 + rc.BitTree(_mid, posState << 3, 3);
            return 16 + rc.BitTree(_high, 0, 8);
        }
    }

    private sealed class RangeDecoder
    {
        private readonly byte[] _in;
        private int _p;
        private uint _range = 0xFFFFFFFF, _code;

        public RangeDecoder(byte[] input)
        {
            _in = input;
            if (input.Length < 5 || input[0] != 0) throw new InvalidDataException();
            _code = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(1, 4));
            _p = 5;
        }

        private byte Next() => _p < _in.Length ? _in[_p++] : throw new InvalidDataException();

        public int Bit(ushort[] probs, int i)
        {
            uint prob = probs[i];
            var bound = (_range >> 11) * prob;
            int bit;
            if (_code < bound)
            {
                _range = bound;
                probs[i] = (ushort)(prob + ((2048 - prob) >> 5));
                bit = 0;
            }
            else
            {
                _range -= bound;
                _code -= bound;
                probs[i] = (ushort)(prob - (prob >> 5));
                bit = 1;
            }
            if (_range < 1u << 24)
            {
                _range <<= 8;
                _code = (_code << 8) | Next();
            }
            return bit;
        }

        public int BitTree(ushort[] probs, int offset, int bits)
        {
            var m = 1;
            for (var i = 0; i < bits; i++) m = (m << 1) | Bit(probs, offset + m);
            return m - (1 << bits);
        }

        public int ReverseBitTree(ushort[] probs, int offset, int bits)
        {
            int m = 1, sym = 0;
            for (var i = 0; i < bits; i++)
            {
                var bit = Bit(probs, offset + m);
                m = (m << 1) | bit;
                sym |= bit << i;
            }
            return sym;
        }

        public uint Direct(int bits)
        {
            uint res = 0;
            for (; bits > 0; bits--)
            {
                _range >>= 1;
                if (_code >= _range)
                {
                    _code -= _range;
                    res = (res << 1) | 1;
                }
                else res <<= 1;
                if (_range < 1u << 24)
                {
                    _range <<= 8;
                    _code = (_code << 8) | Next();
                }
            }
            return res;
        }
    }
}
