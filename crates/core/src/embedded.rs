//! 找出拼在视频后面的压缩包。
//!
//! 有些资源是“一段能播放的视频 + 压缩包”，扩展名是 .mp4 等。7-Zip 只在文件开头约 8 MB 内找压缩包，视频再长就打不开。
//! 这里算出压缩包真正的起点，之后从那里开始读，不用复制文件：
//! 1. 视频格式自己记着每一段的长度，顺着跳到视频结尾，后面就是压缩包（zip、rar、7z 都适用）。
//! 2. zip 的目录在文件末尾，从目录倒推起点，不依赖视频的结构。
//! 3. 都没找到、但扩展名是压缩格式时（用户自己改过名），才从头扫描 rar 和 7z 的文件头。

use std::fs::File;
use std::io::{self, BufReader, Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::{LazyLock, Mutex};
use std::time::SystemTime;

use regex::bytes::Regex;

use crate::naming::{self, Signature};
use crate::zipcheck;

/// 压缩包在文件里的起点和格式。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Embedded {
    pub offset: u64,
    pub kind: Signature,
}

/// 视频结尾和压缩包之间可能有少量填充，往后找这么多字节。
const GAP: u64 = 1 << 20;
/// 从头扫描时最多扫这么多。
const DEEP_SCAN_MAX: u64 = 4 << 30;
const MAX_BOXES: usize = 200_000;

static ARCHIVE_HEAD: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"(?-u)7z\xBC\xAF\x27\x1C|Rar!\x1A\x07[\x00\x01]").unwrap());

/// 文件开头是不是常见的视频格式。
pub fn is_video(head: &[u8]) -> bool {
    is_mp4(head)
        || head.starts_with(&EBML)
        || is_avi(head)
        || head.starts_with(b"FLV\x01")
        || head.starts_with(&[0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11]) // wmv、asf
        || head.starts_with(&[0, 0, 1, 0xBA]) // mpg、vob
        || [0, 188, 376].iter().all(|&i| head.get(i) == Some(&0x47)) // ts
}

const EBML: [u8; 4] = [0x1A, 0x45, 0xDF, 0xA3];

fn is_mp4(h: &[u8]) -> bool {
    h.len() >= 8 && [b"ftyp", b"moov", b"mdat", b"wide", b"free", b"skip"].iter().any(|t| h[4..8] == **t)
}

fn is_avi(h: &[u8]) -> bool {
    h.len() >= 12 && h[..4] == *b"RIFF" && h[8..12] == *b"AVI "
}

/// 文件是视频、后面又拼了压缩包时，返回压缩包的位置。不是视频的文件只读开头几百字节。
pub fn find_in_file(path: &Path) -> Option<Embedded> {
    let mut f = BufReader::new(File::open(path).ok()?);
    let head = read_up_to(&mut f, 0, 512)?;
    if !is_video(&head) {
        return None;
    }
    if let Some(e) = find(&mut f) {
        return Some(e);
    }
    let name = path.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default();
    if naming::is_archive_by_name(&name) { deep_scan_cached(path, &mut f) } else { None }
}

/// 按视频结构和 zip 目录查找，只读很少的数据。
pub fn find<S: Read + Seek>(s: &mut S) -> Option<Embedded> {
    let len = s.seek(SeekFrom::End(0)).ok()?;
    let head = read_up_to(s, 0, 16)?;
    let end = if is_mp4(&head) {
        match walk_mp4(s, len) {
            Walk::Archive(e) => return Some(e),
            Walk::End(p) => Some(p),
            Walk::Unknown => None,
        }
    } else if head.starts_with(&EBML) {
        mkv_end(s, len)
    } else if is_avi(&head) {
        avi_end(s, len)
    } else {
        None
    };
    if let Some(end) = end.filter(|&e| e > 0 && e < len) {
        if let Some(kind) = archive_at(s, end) {
            return Some(Embedded { offset: end, kind });
        }
        if let Some(e) = scan(s, end, len.min(end + GAP)) {
            return Some(e);
        }
    }
    zip_by_directory(s, len)
}

fn read_up_to<S: Read + Seek>(s: &mut S, pos: u64, n: usize) -> Option<Vec<u8>> {
    s.seek(SeekFrom::Start(pos)).ok()?;
    let mut buf = Vec::with_capacity(n);
    s.by_ref().take(n as u64).read_to_end(&mut buf).ok()?;
    Some(buf)
}

/// 这个位置是不是一个压缩包的开头。除了文件头，还核对紧跟着的头部，避免碰巧相同。
fn archive_at<S: Read + Seek>(s: &mut S, pos: u64) -> Option<Signature> {
    let h = read_up_to(s, pos, 64)?;
    let ok = match naming::detect(&h) {
        Signature::Zip => h.starts_with(b"PK\x03\x04"),
        Signature::SevenZip => h.len() >= 32 && crc32fast::hash(&h[12..32]).to_le_bytes() == h[8..12],
        Signature::Rar if h.get(6) == Some(&0) => h.get(9) == Some(&0x73),
        Signature::Rar => rar5_header_ok(s, pos + 8),
        _ => false,
    };
    ok.then(|| naming::detect(&h))
}

/// rar5 的第一个头部：CRC32、长度、类型（1 是主头部，4 是加密头部）。
fn rar5_header_ok<S: Read + Seek>(s: &mut S, pos: u64) -> bool {
    let Some(h) = read_up_to(s, pos, 7) else { return false };
    if h.len() < 7 {
        return false;
    }
    let (mut size, mut n) = (0usize, 0);
    loop {
        let b = h[4 + n];
        size |= ((b & 0x7F) as usize) << (7 * n);
        n += 1;
        if b & 0x80 == 0 {
            break;
        }
        if n == 3 {
            return false;
        }
    }
    let Some(data) = read_up_to(s, pos + 4, n + size) else { return false };
    data.len() == n + size && matches!(data.get(n), Some(1 | 4)) && crc32fast::hash(&data).to_le_bytes() == h[..4]
}

enum Walk {
    /// 整个压缩包包在某一段里面。
    Archive(Embedded),
    End(u64),
    Unknown,
}

/// mp4 是一串“长度 + 类型”的数据段，逐段跳过，直到不是合法的段。
fn walk_mp4<S: Read + Seek>(s: &mut S, len: u64) -> Walk {
    let mut pos = 0u64;
    for _ in 0..MAX_BOXES {
        let Some(h) = read_up_to(s, pos, 16) else { return Walk::Unknown };
        if h.len() < 8 || !h[4..8].iter().all(|&b| (0x20..0x7F).contains(&b) || b == 0xA9) {
            return Walk::End(pos);
        }
        let (size, head) = match u32::from_be_bytes(h[..4].try_into().unwrap()) {
            1 if h.len() == 16 => (u64::from_be_bytes(h[8..].try_into().unwrap()), 16),
            n => (n as u64, 8),
        };
        // 0 表示这一段一直到文件末尾
        if size == 0 || size >= head {
            if let Some(kind) = archive_at(s, pos + head) {
                return Walk::Archive(Embedded { offset: pos + head, kind });
            }
        }
        if size == 0 {
            return Walk::Unknown;
        }
        match pos.checked_add(size).filter(|&e| size >= head && e <= len) {
            Some(e) => pos = e,
            None => return Walk::End(pos),
        }
    }
    Walk::Unknown
}

/// EBML 的变长整数：返回 (值, 字节数)。keep 为真时保留长度标记（读编号用）；长度未知时值为 None。
fn vint(b: &[u8], keep: bool) -> Option<(Option<u64>, usize)> {
    let first = *b.first()?;
    let n = first.leading_zeros() as usize + 1;
    if n > 8 || b.len() < n {
        return None;
    }
    let raw = b[..n].iter().fold(0u64, |v, &x| (v << 8) | x as u64);
    let mask = (1u64 << (7 * n)) - 1;
    Some((if keep { Some(raw) } else { Some(raw & mask).filter(|&v| v != mask) }, n))
}

/// mkv、webm：最外层是 EBML 头和 Segment，各自带长度。长度未知时返回 None。
fn mkv_end<S: Read + Seek>(s: &mut S, len: u64) -> Option<u64> {
    let mut pos = 0u64;
    for _ in 0..1000 {
        let h = read_up_to(s, pos, 16)?;
        let Some((Some(id), n)) = vint(&h, true) else { return Some(pos) };
        // EBML 头、Segment、填充、校验
        if ![0x1A45_DFA3, 0x1853_8067, 0xEC, 0xBF].contains(&id) {
            return Some(pos);
        }
        let (size, m) = vint(&h[n..], false)?;
        pos = pos.checked_add((n + m) as u64)?.checked_add(size?).filter(|&e| e <= len)?;
    }
    None
}

/// avi：一个或多个 RIFF 块。
fn avi_end<S: Read + Seek>(s: &mut S, len: u64) -> Option<u64> {
    let mut pos = 0u64;
    loop {
        let h = read_up_to(s, pos, 12)?;
        if h.len() < 12 || h[..4] != *b"RIFF" || h[8..11] != *b"AVI" {
            return Some(pos);
        }
        let size = u32::from_le_bytes(h[4..8].try_into().unwrap()) as u64;
        pos = (pos + 8 + size + (size & 1)).min(len);
    }
}

/// 由末尾的 zip 目录倒推起点。目录里的位置可能从 zip 开头算，也可能已经改成从整个文件开头算。
fn zip_by_directory<S: Read + Seek>(s: &mut S, len: u64) -> Option<Embedded> {
    let cd = zipcheck::find_central_directory(s)?;
    // 目录后面还有别的数据时，可能是 rar 等里面存着的 zip，不能当成整个压缩包
    if cd.end != len || cd.count == 0 || cd.size > 64 << 20 {
        return None;
    }
    let data = read_up_to(s, cd.start, cd.size as usize)?;
    let first = zipcheck::min_local_offset(&data, cd.count)?.wrapping_add(cd.shift);
    if first >= cd.start || archive_at(s, first) != Some(Signature::Zip) {
        return None;
    }
    let offset = if cd.shift == 0 { first } else { cd.shift };
    (offset > 0 && offset <= first).then_some(Embedded { offset, kind: Signature::Zip })
}

/// 在 [from, to) 里找 rar 或 7z 的开头。
fn scan<S: Read + Seek>(s: &mut S, from: u64, to: u64) -> Option<Embedded> {
    const CHUNK: usize = 4 << 20;
    let mut pos = from;
    while pos < to {
        let buf = read_up_to(s, pos, CHUNK.min((to - pos) as usize))?;
        for m in ARCHIVE_HEAD.find_iter(&buf) {
            let offset = pos + m.start() as u64;
            if let Some(kind) = archive_at(s, offset) {
                return Some(Embedded { offset, kind });
            }
        }
        // 留几个字节重叠，避免文件头正好跨在两块之间
        if buf.len() <= 8 || pos + buf.len() as u64 >= to {
            break;
        }
        pos += buf.len() as u64 - 7;
    }
    None
}

/// 处理一个压缩包时会多次打开它，记住上一次扫描的结果，不重复扫描。
fn deep_scan_cached<S: Read + Seek>(path: &Path, s: &mut S) -> Option<Embedded> {
    type Key = (PathBuf, u64, Option<SystemTime>);
    static LAST: Mutex<Option<(Key, Option<Embedded>)>> = Mutex::new(None);
    let meta = std::fs::metadata(path).ok()?;
    let key = (path.to_path_buf(), meta.len(), meta.modified().ok());
    if let Some((k, r)) = LAST.lock().unwrap().as_ref() {
        if *k == key {
            return *r;
        }
    }
    let r = scan(s, 0, meta.len().min(DEEP_SCAN_MAX));
    *LAST.lock().unwrap() = Some((key, r));
    r
}

/// 从 start 开始读，把后面的部分当成一个完整的文件。
pub struct OffsetReader<R> {
    inner: R,
    start: u64,
}

impl<R: Seek> OffsetReader<R> {
    pub fn new(mut inner: R, start: u64) -> io::Result<Self> {
        inner.seek(SeekFrom::Start(start))?;
        Ok(Self { inner, start })
    }
}

impl<R: Read> Read for OffsetReader<R> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        self.inner.read(buf)
    }
}

impl<R: Seek> Seek for OffsetReader<R> {
    fn seek(&mut self, pos: SeekFrom) -> io::Result<u64> {
        let target = match pos {
            SeekFrom::Start(n) => n as i128,
            SeekFrom::Current(d) => self.inner.stream_position()? as i128 - self.start as i128 + d as i128,
            SeekFrom::End(d) => self.inner.seek(SeekFrom::End(0))? as i128 - self.start as i128 + d as i128,
        };
        if target < 0 {
            return Err(io::Error::new(io::ErrorKind::InvalidInput, "位置不能小于 0"));
        }
        self.inner.seek(SeekFrom::Start(self.start + target as u64))?;
        Ok(target as u64)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    fn boxed(kind: &[u8; 4], body: &[u8]) -> Vec<u8> {
        let mut v = (body.len() as u32 + 8).to_be_bytes().to_vec();
        v.extend_from_slice(kind);
        v.extend_from_slice(body);
        v
    }

    fn mp4() -> Vec<u8> {
        let mut v = boxed(b"ftyp", b"isom\0\0\x02\0isomiso2");
        // 64 位长度的段
        v.extend_from_slice(&[0, 0, 0, 1]);
        v.extend_from_slice(b"mdat");
        v.extend_from_slice(&(16 + 5000u64).to_be_bytes());
        v.extend_from_slice(&[0x55; 5000]);
        v.extend(boxed(b"moov", &[7; 300]));
        v
    }

    fn mkv() -> Vec<u8> {
        let mut v = EBML.to_vec();
        v.extend_from_slice(&[0x84, 1, 2, 3, 4]);
        v.extend_from_slice(&[0x18, 0x53, 0x80, 0x67, 0x50, 0x00]); // 长度 0x1000
        v.extend_from_slice(&[9; 0x1000]);
        v
    }

    fn avi() -> Vec<u8> {
        let mut v = Vec::new();
        for kind in [b"AVI ", b"AVIX"] {
            v.extend_from_slice(b"RIFF");
            v.extend_from_slice(&1004u32.to_le_bytes());
            v.extend_from_slice(kind);
            v.extend_from_slice(&[3; 1000]);
        }
        v
    }

    fn sevenz() -> Vec<u8> {
        let mut v = b"7z\xBC\xAF\x27\x1C\0\x04".to_vec();
        let start = [5u8; 20];
        v.extend_from_slice(&crc32fast::hash(&start).to_le_bytes());
        v.extend_from_slice(&start);
        v.extend_from_slice(&[1; 500]);
        v
    }

    fn rar5() -> Vec<u8> {
        let mut v = b"Rar!\x1A\x07\x01\0".to_vec();
        let block = [3u8, 1, 0, 0];
        v.extend_from_slice(&crc32fast::hash(&block).to_le_bytes());
        v.extend_from_slice(&block);
        v.extend_from_slice(&[1; 500]);
        v
    }

    fn rar4() -> Vec<u8> {
        let mut v = b"Rar!\x1A\x07\0\xCF\x90\x73\0\0\x0D\0".to_vec();
        v.extend_from_slice(&[1; 500]);
        v
    }

    /// 只有一个未加密文件的 zip；base 是写进目录里的位置要加上的值，zip64 时用 64 位字段。
    fn zip(base: u64, zip64: bool) -> Vec<u8> {
        let mut v = b"PK\x03\x04\x14\0\0\0\0\0\0\0\0\0".to_vec();
        v.extend_from_slice(&crc32fast::hash(b"hi").to_le_bytes());
        v.extend_from_slice(&[2, 0, 0, 0, 2, 0, 0, 0, 1, 0, 0, 0]);
        v.extend_from_slice(b"ahi");
        let cd = v.len() as u64;
        v.extend_from_slice(b"PK\x01\x02\x14\0\x14\0\0\0\0\0\0\0\0\0");
        v.extend_from_slice(&crc32fast::hash(b"hi").to_le_bytes());
        v.extend_from_slice(&[2, 0, 0, 0, 2, 0, 0, 0, 1, 0]);
        v.extend_from_slice(&(if zip64 { 12u16 } else { 0 }).to_le_bytes());
        v.extend_from_slice(&[0; 10]);
        v.extend_from_slice(&(if zip64 { u32::MAX } else { base as u32 }).to_le_bytes());
        v.push(b'a');
        if zip64 {
            v.extend_from_slice(&[1, 0, 8, 0]);
            v.extend_from_slice(&base.to_le_bytes());
        }
        let size = v.len() as u64 - cd;
        if zip64 {
            let pos = v.len() as u64;
            v.extend_from_slice(b"PK\x06\x06");
            v.extend_from_slice(&44u64.to_le_bytes());
            v.extend_from_slice(&[45, 0, 45, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
            for n in [1, 1, size, cd + base] {
                v.extend_from_slice(&n.to_le_bytes());
            }
            v.extend_from_slice(b"PK\x06\x07\0\0\0\0");
            v.extend_from_slice(&(pos + base).to_le_bytes());
            v.extend_from_slice(&1u32.to_le_bytes());
        }
        v.extend_from_slice(b"PK\x05\x06\0\0\0\0\x01\0\x01\0");
        v.extend_from_slice(&(size as u32).to_le_bytes());
        v.extend_from_slice(&(if zip64 { u32::MAX } else { (cd + base) as u32 }).to_le_bytes());
        v.extend_from_slice(&[0, 0]);
        v
    }

    fn check(video: &[u8], archive: &[u8], kind: Signature, note: &str) {
        let mut all = video.to_vec();
        all.extend_from_slice(archive);
        assert_eq!(find(&mut Cursor::new(&all)), Some(Embedded { offset: video.len() as u64, kind }), "{note}");
    }

    #[test]
    fn archives_after_video() {
        for (name, video) in [("mp4", mp4()), ("mkv", mkv()), ("avi", avi())] {
            assert!(is_video(&video), "{name}");
            assert_eq!(find(&mut Cursor::new(&video)), None, "普通 {name}");
            check(&video, &sevenz(), Signature::SevenZip, name);
            check(&video, &rar5(), Signature::Rar, name);
            check(&video, &rar4(), Signature::Rar, name);
            for zip64 in [false, true] {
                check(&video, &zip(0, zip64), Signature::Zip, name);
                check(&video, &zip(video.len() as u64, zip64), Signature::Zip, name);
            }
            // 中间有填充
            let mut padded = video.clone();
            padded.extend_from_slice(&[0xFF; 3000]);
            check(&padded, &rar5(), Signature::Rar, name);
            check(&padded, &sevenz(), Signature::SevenZip, name);
        }
    }

    /// 视频结构走不通时，zip 仍能从末尾的目录找到。
    #[test]
    fn zip_from_directory() {
        let mut video = b"FLV\x01".to_vec();
        video.extend_from_slice(&[8; 9000]);
        for zip64 in [false, true] {
            check(&video, &zip(0, zip64), Signature::Zip, "从 zip 开头算");
            check(&video, &zip(video.len() as u64, zip64), Signature::Zip, "从文件开头算");
        }
    }

    /// 压缩包被包在 mp4 的一段里；以及 rar 末尾附近存着一个 zip，不能误认成那个 zip。
    #[test]
    fn wrapped_and_nested() {
        let mut v = boxed(b"ftyp", b"isom");
        v.extend(boxed(b"free", &sevenz()));
        assert_eq!(find(&mut Cursor::new(&v)), Some(Embedded { offset: 20, kind: Signature::SevenZip }));

        let mut rar = rar5();
        rar.extend(zip(0, false));
        rar.extend_from_slice(b"rar end");
        check(&mp4(), &rar, Signature::Rar, "rar 里存着 zip");
        let mut flv = b"FLV\x01".to_vec();
        flv.extend(rar);
        assert_eq!(find(&mut Cursor::new(&flv)), None);
    }

    #[test]
    fn broken_heads_ignored() {
        let mut bad = sevenz();
        bad[20] ^= 1;
        let mut v = mp4();
        v.extend(bad);
        v.extend_from_slice(b"Rar!\x1A\x07\x01\0 not really");
        assert_eq!(find(&mut Cursor::new(&v)), None);
        // 截断、长度乱写的数据不能崩溃
        for n in 0..v.len().min(80) {
            find(&mut Cursor::new(&v[..n]));
        }
        assert_eq!(find(&mut Cursor::new(b"\xFF\xFF\xFF\xFFmdatxx".to_vec())), None);
    }

    /// 扩展名是视频时不扫描整个文件；改成压缩格式的扩展名后才扫描。
    #[test]
    fn deep_scan_needs_archive_name() {
        let dir = std::env::temp_dir().join(format!("bu-embedded-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let mut data = b"FLV\x01".to_vec();
        data.resize((4 << 20) - 3, 8); // 文件头跨在两块之间
        let offset = data.len() as u64;
        data.extend(rar5());
        let (video, renamed) = (dir.join("a.flv"), dir.join("a.zip"));
        std::fs::write(&video, &data).unwrap();
        std::fs::write(&renamed, &data).unwrap();
        assert_eq!(find_in_file(&video), None);
        for _ in 0..2 {
            assert_eq!(find_in_file(&renamed), Some(Embedded { offset, kind: Signature::Rar }));
        }
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn offset_reader() {
        let mut r = OffsetReader::new(Cursor::new(b"videoHELLO".to_vec()), 5).unwrap();
        let mut s = String::new();
        r.read_to_string(&mut s).unwrap();
        assert_eq!(s, "HELLO");
        assert_eq!(r.seek(SeekFrom::End(-2)).unwrap(), 3);
        assert_eq!(r.seek(SeekFrom::Current(-2)).unwrap(), 1);
        let mut b = [0; 2];
        r.read_exact(&mut b).unwrap();
        assert_eq!(&b, b"EL");
        assert!(r.seek(SeekFrom::End(-6)).is_err());
    }
}
