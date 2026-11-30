using System.Text;

namespace OnlyUnzip.Core;

/// <summary>
/// 识别 zip 文件名的编码。zip 只有一个“是否 UTF-8”的标志位，没有标志时各软件写入的编码不一，
/// 7-Zip 默认按系统代码页解读，遇到日文包或未加标志的 UTF-8 包就会乱码。
/// 这里直接读取中央目录里的原始文件名字节，按 UTF-8、GBK、Shift-JIS 依次严格解码判断。
/// </summary>
public static class ZipEncodingDetector
{
    static ZipEncodingDetector()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>返回 7-Zip -mcp 需要的代码页；不需要指定或无法判断时返回 null。</summary>
    public static string? Detect(string zipPath)
    {
        List<byte[]> names;
        try
        {
            names = ReadRawNames(zipPath, out var allUtf8Flag);
            if (allUtf8Flag) return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
        var nonAscii = names.Where(n => n.Any(b => b >= 0x80)).ToList();
        if (nonAscii.Count == 0) return null;

        if (nonAscii.All(n => TryDecode(n, new UTF8Encoding(false, true), out _))) return "65001";

        var gbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        var sjis = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        var gbkText = DecodeAll(nonAscii, gbk);
        var sjisText = DecodeAll(nonAscii, sjis);

        if (gbkText is not null && sjisText is null) return "936";
        if (sjisText is not null && gbkText is null) return "932";
        if (gbkText is null || sjisText is null) return null;

        // 两种都能解码时打分：日文名里通常有假名，按 GBK 解读会变成大量生僻字
        return Score(sjisText, japanese: true) > Score(gbkText, japanese: false) ? "932" : "936";
    }

    private static string? DecodeAll(List<byte[]> names, Encoding enc)
    {
        var sb = new StringBuilder();
        foreach (var n in names)
        {
            if (!TryDecode(n, enc, out var text)) return null;
            sb.Append(text);
        }
        return sb.ToString();
    }

    private static bool TryDecode(byte[] bytes, Encoding enc, out string text)
    {
        try
        {
            text = enc.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            return false;
        }
    }

    private static double Score(string text, bool japanese)
    {
        double score = 0;
        foreach (var c in text)
        {
            if (c is >= '぀' and <= 'ヿ') score += japanese ? 2 : 0; // 假名
            else if (c is >= '一' and <= '鿿') score += 1; // 常用汉字区
            else if (c is >= '｡' and <= 'ﾟ') score -= 1; // 半角片假名，乱码时常见
            else if (c is >= '' and <= '') score -= 3; // 私用区，必定是乱码
        }
        return score / Math.Max(1, text.Length);
    }

    /// <summary>读取中央目录中的原始文件名。</summary>
    public static List<byte[]> ReadRawNames(string path, out bool allUtf8Flag)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var tailSize = (int)Math.Min(fs.Length, 22 + 65535);
        var tail = new byte[tailSize];
        fs.Seek(-tailSize, SeekOrigin.End);
        fs.ReadExactly(tail);
        var eocd = -1;
        for (var i = tailSize - 22; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 5 && tail[i + 3] == 6) { eocd = i; break; }
        }
        if (eocd < 0) throw new InvalidDataException("没有找到 zip 目录结尾");
        var count = BitConverter.ToUInt16(tail, eocd + 10);
        var cdSize = BitConverter.ToUInt32(tail, eocd + 12);
        var eocdPos = fs.Length - tailSize + eocd;
        // 以目录结尾的位置倒推中央目录起点，兼容压缩包前面拼接了其他数据的情况
        var cdStart = eocdPos - cdSize;
        if (cdStart < 0 || cdSize == 0xFFFFFFFF || count == 0xFFFF) throw new InvalidDataException("不支持的 zip 目录");
        var cd = new byte[cdSize];
        fs.Seek(cdStart, SeekOrigin.Begin);
        fs.ReadExactly(cd);

        var names = new List<byte[]>();
        allUtf8Flag = true;
        var p = 0;
        for (var n = 0; n < count && p + 46 <= cd.Length; n++)
        {
            if (BitConverter.ToUInt32(cd, p) != 0x02014B50) break;
            var flags = BitConverter.ToUInt16(cd, p + 8);
            var nameLen = BitConverter.ToUInt16(cd, p + 28);
            var extraLen = BitConverter.ToUInt16(cd, p + 30);
            var commentLen = BitConverter.ToUInt16(cd, p + 32);
            if (p + 46 + nameLen > cd.Length) break;
            names.Add(cd.AsSpan(p + 46, nameLen).ToArray());
            if ((flags & 0x0800) == 0) allUtf8Flag = false;
            p += 46 + nameLen + extraLen + commentLen;
        }
        if (names.Count == 0) allUtf8Flag = false;
        return names;
    }
}
