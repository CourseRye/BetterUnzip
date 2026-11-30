using System.Text.RegularExpressions;

namespace OnlyUnzip.Core;

/// <summary>压缩文件名相关规则：分卷识别、首个分卷推断、去除压缩扩展名。</summary>
public static class ArchiveNaming
{
    private sealed record VolumeRule(Regex Pattern, string FirstSuffix);

    // 与旧版 lzytools_archive 的规则和顺序保持一致
    private static readonly VolumeRule[] VolumeRules =
    {
        new(new Regex(@"^(.+)\.7z\.(\d+)$", RegexOptions.IgnoreCase), ".7z.001"),
        new(new Regex(@"^(.+)\.part(\d+)\.rar$", RegexOptions.IgnoreCase), ".part{n}.rar"),
        new(new Regex(@"^(.+)\.part(\d+)\.exe$", RegexOptions.IgnoreCase), ".part{n}.exe"),
        new(new Regex(@"^(.+)\.part(\d+)$", RegexOptions.IgnoreCase), ".part{n}"),
        new(new Regex(@"^(.+)\.zip$", RegexOptions.IgnoreCase), ""),
        new(new Regex(@"^(.+)\.z(\d+)$", RegexOptions.IgnoreCase), ".zip"),
        new(new Regex(@"^(.+)\.zip\.(\d+)$", RegexOptions.IgnoreCase), ".zip.001"),
        new(new Regex(@"^(.+)\.bz2\.(\d+)$", RegexOptions.IgnoreCase), ".bz2.001"),
        new(new Regex(@"^(.+)\.gz\.(\d+)$", RegexOptions.IgnoreCase), ".gz.001"),
        new(new Regex(@"^(.+)\.tar\.(\d+)$", RegexOptions.IgnoreCase), ".tar.001"),
        new(new Regex(@"^(.+)\.wim\.(\d+)$", RegexOptions.IgnoreCase), ".wim.001"),
        new(new Regex(@"^(.+)\.xz\.(\d+)$", RegexOptions.IgnoreCase), ".xz.001"),
    };

    /// <summary>按扩展名即可认定为压缩文件的扩展名。</summary>
    public static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "zip", "rar", "7z", "tar", "gz", "tgz", "xz", "txz", "bz2", "tbz", "tbz2", "iso", "cab", "wim", "arj",
        "lzh", "lha", "zst", "tzst", "lzma", "cpio",
    };

    /// <summary>本身是压缩格式、但不应当作压缩包处理的扩展名，例如 Office 文档和安装包。</summary>
    public static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "xls", "xlsx", "xlsm", "doc", "docx", "docm", "ppt", "pptx", "pptm", "csv", "odt", "ods", "odp", "epub",
        "kmz", "cbz", "ipa", "jar", "war", "ear", "aar", "xpi", "crx", "vsix", "nupkg", "whl", "apk", "exe",
        "appx", "msix", "aab", "xapk", "vpk", "pck", "ba2", "love", "mcpack", "mcworld", "bsa", "mpq", "sav",
        "dat", "pak", "quicksave", "autosave", "app",
    };

    private static Match? MatchVolume(string fileName, out VolumeRule? rule)
    {
        foreach (var r in VolumeRules)
        {
            var m = r.Pattern.Match(fileName);
            if (m.Success)
            {
                rule = r;
                return m;
            }
        }
        rule = null;
        return null;
    }

    public static string Extension(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        return ext.Length > 1 ? ext[1..].Trim() : string.Empty;
    }

    public static bool IsVolumeName(string fileName) => MatchVolume(fileName, out _) is not null;

    /// <summary>是否为真正的多卷文件名，排除单独的 .zip（它只在存在 .z01 时才是分卷）。</summary>
    public static bool IsStrictVolumeName(string fileName) =>
        MatchVolume(fileName, out var rule) is not null && rule!.FirstSuffix.Length > 0;

    public static bool IsArchiveByName(string fileName) =>
        ArchiveExtensions.Contains(Extension(fileName)) || IsVolumeName(fileName);

    public static bool IsExcluded(string fileName) => ExcludedExtensions.Contains(Extension(fileName));

    /// <summary>推断首个分卷的文件名；不是分卷文件名时返回 null。</summary>
    public static string? GuessFirstVolume(string fileName)
    {
        var m = MatchVolume(fileName, out var rule);
        if (m is null) return null;
        if (rule!.FirstSuffix.Length == 0) return m.Value;
        var suffix = rule.FirstSuffix;
        if (suffix.Contains("{n}")) suffix = suffix.Replace("{n}", "1".PadLeft(m.Groups[2].Value.Length, '0'));
        return m.Groups[1].Value + suffix;
    }

    /// <summary>
    /// 去掉压缩扩展名后的标题，用于同名文件夹和改写文件名。
    /// 分卷去掉分卷后缀；普通文件去掉最后一个扩展名，.tar.gz 这类双扩展名一并去掉。
    /// </summary>
    public static string GetTitle(string fileName)
    {
        var m = MatchVolume(fileName, out _);
        if (m is not null) return m.Groups[1].Value;
        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext) || ext.Length > 16) return fileName;
        var title = fileName[..^ext.Length];
        if (title.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) title = title[..^4];
        return title.Length == 0 ? fileName : title;
    }
}

/// <summary>通过文件头识别压缩格式。</summary>
public static class ArchiveSignature
{
    public enum Format { None, SevenZip, Zip, Rar, GZip, XZ, BZip2, Tar }

    public static Format Detect(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[512];
            var read = fs.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return Detect(buffer.AsSpan(0, read));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Format.None;
        }
    }

    public static Format Detect(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C })) return Format.SevenZip;
        if (head.StartsWith("Rar!\x1A\x07"u8)) return Format.Rar;
        if (head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B &&
            ((head[2] == 3 && head[3] == 4) || (head[2] == 5 && head[3] == 6) || (head[2] == 7 && head[3] == 8)))
            return Format.Zip;
        if (head.StartsWith(new byte[] { 0x1F, 0x8B })) return Format.GZip;
        if (head.StartsWith(new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 })) return Format.XZ;
        if (head.StartsWith("BZh"u8)) return Format.BZip2;
        if (head.Length >= 262 && head.Slice(257, 5).SequenceEqual("ustar"u8)) return Format.Tar;
        return Format.None;
    }
}
