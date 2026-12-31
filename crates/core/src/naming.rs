//! 压缩文件名相关规则：分卷识别、首个分卷推断、去除压缩扩展名，以及按文件头识别压缩格式。

use std::cmp::Ordering;
use std::fs::File;
use std::io::Read;
use std::path::Path;
use std::sync::LazyLock;

use regex::{Captures, Regex};

struct VolumeRule {
    pattern: Regex,
    /// 首个分卷的后缀；`{n}` 按原文件的位数补零成 1。空字符串表示单独的 .zip（只有存在 .z01 时才是分卷）。
    first_suffix: &'static str,
}

// 与旧版 lzytools_archive 的规则和顺序保持一致
static VOLUME_RULES: LazyLock<Vec<VolumeRule>> = LazyLock::new(|| {
    [
        (r"^(.+)\.7z\.(\d+)$", ".7z.001"),
        (r"^(.+)\.part(\d+)\.rar$", ".part{n}.rar"),
        (r"^(.+)\.part(\d+)\.exe$", ".part{n}.exe"),
        (r"^(.+)\.part(\d+)$", ".part{n}"),
        (r"^(.+)\.zip$", ""),
        (r"^(.+)\.z(\d+)$", ".zip"),
        (r"^(.+)\.zip\.(\d+)$", ".zip.001"),
        (r"^(.+)\.bz2\.(\d+)$", ".bz2.001"),
        (r"^(.+)\.gz\.(\d+)$", ".gz.001"),
        (r"^(.+)\.tar\.(\d+)$", ".tar.001"),
        (r"^(.+)\.wim\.(\d+)$", ".wim.001"),
        (r"^(.+)\.xz\.(\d+)$", ".xz.001"),
    ]
    .into_iter()
    .map(|(p, s)| VolumeRule { pattern: Regex::new(&format!("(?i){p}")).unwrap(), first_suffix: s })
    .collect()
});

/// 按扩展名即可认定为压缩文件的扩展名。
const ARCHIVE_EXTENSIONS: &[&str] = &[
    "zip", "rar", "7z", "tar", "gz", "tgz", "xz", "txz", "bz2", "tbz", "tbz2", "iso", "cab", "wim", "arj", "lzh",
    "lha", "zst", "tzst", "lzma", "cpio",
];

/// 本身是压缩格式、但不应当作压缩包处理的扩展名，例如 Office 文档和安装包。
const EXCLUDED_EXTENSIONS: &[&str] = &[
    "xls", "xlsx", "xlsm", "doc", "docx", "docm", "ppt", "pptx", "pptm", "csv", "odt", "ods", "odp", "epub", "kmz",
    "cbz", "ipa", "jar", "war", "ear", "aar", "xpi", "crx", "vsix", "nupkg", "whl", "apk", "exe", "appx", "msix",
    "aab", "xapk", "vpk", "pck", "ba2", "love", "mcpack", "mcworld", "bsa", "mpq", "sav", "dat", "pak", "quicksave",
    "autosave", "app",
];

fn match_volume(file_name: &str) -> Option<(Captures<'_>, &'static VolumeRule)> {
    VOLUME_RULES.iter().find_map(|r| r.pattern.captures(file_name).map(|c| (c, r)))
}

/// 最后一个扩展名（不含点，去掉两端空白）；没有时为空。
pub fn extension(file_name: &str) -> &str {
    match file_name.rfind('.') {
        Some(i) if i + 1 < file_name.len() => file_name[i + 1..].trim(),
        _ => "",
    }
}

fn contains_ignore_case(list: &[&str], ext: &str) -> bool {
    !ext.is_empty() && list.iter().any(|e| e.eq_ignore_ascii_case(ext))
}

pub fn is_volume_name(file_name: &str) -> bool {
    match_volume(file_name).is_some()
}

/// 是否为真正的多卷文件名，排除单独的 .zip（它只在存在 .z01 时才是分卷）。
pub fn is_strict_volume_name(file_name: &str) -> bool {
    matches!(match_volume(file_name), Some((_, r)) if !r.first_suffix.is_empty())
}

pub fn is_archive_by_name(file_name: &str) -> bool {
    contains_ignore_case(ARCHIVE_EXTENSIONS, extension(file_name)) || is_volume_name(file_name)
}

pub fn is_excluded(file_name: &str) -> bool {
    contains_ignore_case(EXCLUDED_EXTENSIONS, extension(file_name))
}

/// 推断首个分卷的文件名；不是分卷文件名时返回 None。
pub fn guess_first_volume(file_name: &str) -> Option<String> {
    let (caps, rule) = match_volume(file_name)?;
    if rule.first_suffix.is_empty() {
        return Some(caps[0].to_string());
    }
    let mut suffix = rule.first_suffix.to_string();
    if suffix.contains("{n}") {
        let width = caps.get(2).map_or(1, |m| m.as_str().len());
        suffix = suffix.replace("{n}", &format!("{:0>width$}", 1, width = width));
    }
    Some(format!("{}{}", &caps[1], suffix))
}

/// 分卷的编号；单独的 .zip 和不是分卷的返回 None。
pub fn volume_number(file_name: &str) -> Option<u64> {
    match_volume(file_name)?.0.get(2)?.as_str().parse().ok()
}

/// 去掉压缩扩展名后的标题，用于同名文件夹。
/// 分卷去掉分卷后缀；普通文件去掉最后一个扩展名，.tar.gz 这类双扩展名一并去掉。
pub fn get_title(file_name: &str) -> String {
    if let Some((caps, _)) = match_volume(file_name) {
        return caps[1].to_string();
    }
    let Some(dot) = file_name.rfind('.') else { return file_name.to_string() };
    let ext_len = file_name.len() - dot;
    if ext_len <= 1 || file_name[dot..].chars().count() > 16 {
        return file_name.to_string();
    }
    let mut title = &file_name[..dot];
    if title.len() >= 4 && title.as_bytes()[title.len() - 4..].eq_ignore_ascii_case(b".tar") {
        title = &title[..title.len() - 4];
    }
    if title.is_empty() { file_name.to_string() } else { title.to_string() }
}

/// 通过文件头识别出的压缩格式。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Signature {
    None,
    SevenZip,
    Zip,
    Rar,
    GZip,
    Xz,
    BZip2,
    Tar,
}

/// 读文件开头 512 字节识别压缩格式；读不了时为 None。
pub fn detect_file(path: &Path) -> Signature {
    let Ok(mut f) = File::open(path) else { return Signature::None };
    let mut buf = [0u8; 512];
    let mut n = 0;
    while n < buf.len() {
        match f.read(&mut buf[n..]) {
            Ok(0) => break,
            Ok(k) => n += k,
            Err(_) => return Signature::None,
        }
    }
    detect(&buf[..n])
}

pub fn detect(head: &[u8]) -> Signature {
    if head.starts_with(&[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]) {
        return Signature::SevenZip;
    }
    if head.starts_with(b"Rar!\x1A\x07") {
        return Signature::Rar;
    }
    if head.len() >= 4 && head[0] == 0x50 && head[1] == 0x4B && matches!((head[2], head[3]), (3, 4) | (5, 6) | (7, 8)) {
        return Signature::Zip;
    }
    if head.starts_with(&[0x1F, 0x8B]) {
        return Signature::GZip;
    }
    if head.starts_with(&[0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]) {
        return Signature::Xz;
    }
    if head.starts_with(b"BZh") {
        return Signature::BZip2;
    }
    if head.len() >= 262 && &head[257..262] == b"ustar" {
        return Signature::Tar;
    }
    Signature::None
}

/// 自然排序：file2 排在 file10 之前，与资源管理器一致；字母不分大小写。
pub fn natural_cmp(x: &str, y: &str) -> Ordering {
    let a: Vec<char> = x.chars().collect();
    let b: Vec<char> = y.chars().collect();
    let (mut i, mut j) = (0, 0);
    while i < a.len() && j < b.len() {
        if a[i].is_ascii_digit() && b[j].is_ascii_digit() {
            let (si, sj) = (i, j);
            while i < a.len() && a[i].is_ascii_digit() {
                i += 1;
            }
            while j < b.len() && b[j].is_ascii_digit() {
                j += 1;
            }
            let na: String = a[si..i].iter().collect::<String>().trim_start_matches('0').to_string();
            let nb: String = b[sj..j].iter().collect::<String>().trim_start_matches('0').to_string();
            let c = na.len().cmp(&nb.len()).then_with(|| na.cmp(&nb));
            if c != Ordering::Equal {
                return c;
            }
        } else {
            let ca = a[i].to_lowercase().next().unwrap_or(a[i]);
            let cb = b[j].to_lowercase().next().unwrap_or(b[j]);
            let c = ca.cmp(&cb);
            if c != Ordering::Equal {
                return c;
            }
            i += 1;
            j += 1;
        }
    }
    (a.len() - i).cmp(&(b.len() - j))
}

/// 按自然顺序比较两个路径。
pub fn natural_path_cmp(x: &Path, y: &Path) -> Ordering {
    natural_cmp(&x.to_string_lossy(), &y.to_string_lossy())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn volumes() {
        assert_eq!(guess_first_volume("a.part3.rar").as_deref(), Some("a.part1.rar"));
        assert_eq!(guess_first_volume("a.part03.rar").as_deref(), Some("a.part01.rar"));
        assert_eq!(guess_first_volume("a.7z.002").as_deref(), Some("a.7z.001"));
        assert_eq!(guess_first_volume("a.z01").as_deref(), Some("a.zip"));
        assert_eq!(guess_first_volume("A.ZIP").as_deref(), Some("A.ZIP"));
        assert_eq!(guess_first_volume("a.rar"), None);
        assert!(is_strict_volume_name("a.zip.003"));
        assert!(!is_strict_volume_name("a.zip"));
        assert_eq!(get_title("资料.part2.rar"), "资料");
        assert_eq!(get_title("a.tar.gz"), "a");
        assert_eq!(get_title("a.7z"), "a");
        assert_eq!(get_title("noext"), "noext");
        assert_eq!(get_title("重名.7z"), "重名");
        assert_eq!(get_title("中文包.TAR.gz"), "中文包");
        assert!(is_archive_by_name("x.7Z"));
        assert!(is_excluded("x.DOCX"));
        assert!(!is_archive_by_name("x.txt"));
    }

    #[test]
    fn natural() {
        let mut v = vec!["file10", "File2", "file1", "file02b"];
        v.sort_by(|a, b| natural_cmp(a, b));
        assert_eq!(v, ["file1", "File2", "file02b", "file10"]);
    }
}
