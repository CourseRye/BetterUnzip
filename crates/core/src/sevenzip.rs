#![cfg_attr(not(windows), allow(dead_code))]
//! 在本进程内调用 7z.dll 试密码和解压，支持 7-Zip 能处理的全部格式，包括分卷
//! （.7z.001、.zip.001、.part1.rar、.z01）。不再有 7z.exe 兜底。

use std::fs::File;
use std::io::{self, BufReader, Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, LazyLock, Mutex};

use regex::Regex;

use crate::embedded::{self, OffsetReader};
use crate::keys::{KeyProbe, KEY_CACHE};
use crate::models::{ArchiveResult, ResultKind};

/// 处理过程中的进度回调。
pub trait Sink: Send + Sync {
    fn step(&self, _text: &str) {}
    fn password_progress(&self, _done: usize, _total: usize) {}
    fn extract_progress(&self, _percent: u32) {}
    /// 开始往这个文件夹里放解压结果之前调用。
    fn output_dir(&self, _dir: &Path) {}
}

/// 什么都不做的进度回调。
pub struct NoSink;
impl Sink for NoSink {}

/// 并行试密码的线程数。
pub fn default_parallelism() -> usize {
    std::thread::available_parallelism().map(|n| n.get()).unwrap_or(4).clamp(2, 8)
}

pub trait ReadSeek: Read + Seek + Send {}
impl<T: Read + Seek + Send> ReadSeek for T {}

/// 一个压缩包的全部文件：单个文件，或按顺序排好的分卷，第一个是首卷。
#[derive(Clone, Debug)]
pub struct Source {
    pub files: Vec<PathBuf>,
    /// 压缩包在文件里的起点，拼在视频后面时不为 0。
    start: u64,
}

static NUMBERED: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\.\d{3,}$").unwrap());

impl Source {
    pub fn new(files: &[PathBuf]) -> Self {
        let start = match files {
            [one] => embedded::find_in_file(one).map_or(0, |e| e.offset),
            _ => 0,
        };
        Self { files: files.to_vec(), start }
    }

    pub fn first(&self) -> &Path {
        &self.files[0]
    }

    /// .7z.001、.zip.001 这类直接切开的分卷：把各卷首尾相接当成一个文件读。
    pub fn is_numbered_split(&self) -> bool {
        self.files.len() > 1 && NUMBERED.is_match(&self.first().to_string_lossy())
    }

    pub fn open_reader(&self) -> io::Result<Box<dyn ReadSeek>> {
        if self.is_numbered_split() {
            Ok(Box::new(ConcatReader::new(&self.files)?))
        } else {
            let file = BufReader::with_capacity(1 << 16, File::open(self.first())?);
            if self.start > 0 {
                return Ok(Box::new(OffsetReader::new(file, self.start)?));
            }
            Ok(Box::new(file))
        }
    }

    fn head(&self, n: usize) -> Vec<u8> {
        let mut buf = vec![0u8; n];
        let Ok(mut r) = self.open_reader() else { return Vec::new() };
        let mut got = 0;
        while got < n {
            match r.read(&mut buf[got..]) {
                Ok(0) | Err(_) => break,
                Ok(k) => got += k,
            }
        }
        buf.truncate(got);
        buf
    }

    fn key_probe(&self) -> Option<KeyProbe> {
        let mut r = self.open_reader().ok()?;
        KeyProbe::read(&mut r)
    }

    /// 单流格式（gz、xz 等）里没有记文件名时用的名字：去掉最后一个扩展名，.tgz 这类补回 .tar。
    fn default_item_name(&self) -> String {
        let name = self.first().file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default();
        let (stem, ext) = crate::fileops::split_ext(&name);
        let ext = ext.trim_start_matches('.').to_lowercase();
        if ["tgz", "txz", "tbz", "tbz2", "tzst"].contains(&ext.as_str()) {
            format!("{stem}.tar")
        } else if stem.is_empty() || ext.is_empty() {
            format!("{name}~")
        } else {
            stem.to_string()
        }
    }
}

/// 把多个文件首尾相接，当成一个只读文件。
pub struct ConcatReader {
    parts: Vec<File>,
    starts: Vec<u64>,
    pos: u64,
}

impl ConcatReader {
    pub fn new(files: &[PathBuf]) -> io::Result<Self> {
        let mut parts = Vec::new();
        let mut starts = vec![0u64];
        for f in files {
            let file = File::open(f)?;
            let len = file.metadata()?.len();
            starts.push(starts.last().unwrap() + len);
            parts.push(file);
        }
        Ok(Self { parts, starts, pos: 0 })
    }

    fn len(&self) -> u64 {
        *self.starts.last().unwrap()
    }
}

impl Read for ConcatReader {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        let mut total = 0;
        while total < buf.len() && self.pos < self.len() {
            let i = self.starts.partition_point(|&s| s <= self.pos) - 1;
            let part = &mut self.parts[i];
            part.seek(SeekFrom::Start(self.pos - self.starts[i]))?;
            let want = ((self.starts[i + 1] - self.pos) as usize).min(buf.len() - total);
            let n = part.read(&mut buf[total..total + want])?;
            if n == 0 {
                break;
            }
            self.pos += n as u64;
            total += n;
        }
        Ok(total)
    }
}

impl Seek for ConcatReader {
    fn seek(&mut self, pos: SeekFrom) -> io::Result<u64> {
        let p = match pos {
            SeekFrom::Start(n) => n as i128,
            SeekFrom::Current(d) => self.pos as i128 + d as i128,
            SeekFrom::End(d) => self.len() as i128 + d as i128,
        };
        if p < 0 {
            return Err(io::Error::new(io::ErrorKind::InvalidInput, "位置不能小于 0"));
        }
        self.pos = p as u64;
        Ok(self.pos)
    }
}

// ---------- 格式 ----------

const FMT_ZIP: u8 = 0x01;
const FMT_BZIP2: u8 = 0x02;
const FMT_RAR: u8 = 0x03;
const FMT_ARJ: u8 = 0x04;
const FMT_LZH: u8 = 0x06;
const FMT_7Z: u8 = 0x07;
const FMT_CAB: u8 = 0x08;
const FMT_LZMA: u8 = 0x0A;
const FMT_XZ: u8 = 0x0C;
const FMT_ZSTD: u8 = 0x0E;
const FMT_RAR5: u8 = 0xCC;
const FMT_WIM: u8 = 0xE6;
const FMT_ISO: u8 = 0xE7;
const FMT_CPIO: u8 = 0xED;
const FMT_TAR: u8 = 0xEE;
const FMT_GZIP: u8 = 0xEF;

/// 按文件开头和扩展名决定依次尝试的格式。
fn format_candidates(source: &Source) -> Vec<u8> {
    let h = source.head(512);
    let mut list = Vec::new();
    let sig = |p: &[u8]| h.starts_with(p);
    if sig(&[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]) {
        list.push(FMT_7Z);
    } else if sig(b"Rar!\x1A\x07\x01\x00") {
        list.push(FMT_RAR5);
    } else if sig(b"Rar!\x1A\x07\x00") {
        list.push(FMT_RAR);
    } else if sig(b"PK\x03\x04") || sig(b"PK\x05\x06") || sig(b"PK\x07\x08") {
        list.push(FMT_ZIP);
    } else if sig(&[0x1F, 0x8B]) {
        list.push(FMT_GZIP);
    } else if sig(&[0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]) {
        list.push(FMT_XZ);
    } else if sig(b"BZh") {
        list.push(FMT_BZIP2);
    } else if sig(&[0x28, 0xB5, 0x2F, 0xFD]) {
        list.push(FMT_ZSTD);
    } else if sig(b"MSCF") {
        list.push(FMT_CAB);
    } else if sig(b"MSWIM\0\0\0") {
        list.push(FMT_WIM);
    } else if sig(&[0x60, 0xEA]) {
        list.push(FMT_ARJ);
    } else if sig(b"070701") || sig(b"070702") || sig(b"070707") || sig(&[0xC7, 0x71]) || sig(&[0x71, 0xC7]) {
        list.push(FMT_CPIO);
    } else if h.len() >= 262 && &h[257..262] == b"ustar" {
        list.push(FMT_TAR);
    } else if h.len() >= 5 && &h[2..5] == b"-lh" {
        list.push(FMT_LZH);
    }
    // .z01 式的 zip 分卷：首个文件是最后一卷 .zip，开头不是普通的 zip 文件头
    let first = source.first().to_string_lossy().to_lowercase();
    if source.files.len() > 1 && first.ends_with(".zip") && !list.contains(&FMT_ZIP) {
        list.insert(0, FMT_ZIP);
    }
    let by_ext: &[(&str, u8)] = &[
        (".zip", FMT_ZIP), (".7z", FMT_7Z), (".rar", FMT_RAR5), (".tar", FMT_TAR), (".gz", FMT_GZIP),
        (".tgz", FMT_GZIP), (".xz", FMT_XZ), (".txz", FMT_XZ), (".bz2", FMT_BZIP2), (".tbz", FMT_BZIP2),
        (".tbz2", FMT_BZIP2), (".iso", FMT_ISO), (".cab", FMT_CAB), (".wim", FMT_WIM), (".arj", FMT_ARJ),
        (".lzh", FMT_LZH), (".lha", FMT_LZH), (".zst", FMT_ZSTD), (".tzst", FMT_ZSTD), (".lzma", FMT_LZMA),
        (".cpio", FMT_CPIO),
    ];
    for (ext, id) in by_ext {
        if first.ends_with(ext) && !list.contains(id) {
            list.push(*id);
            if *id == FMT_RAR5 {
                list.push(FMT_RAR);
            }
        }
    }
    for id in [FMT_7Z, FMT_ZIP, FMT_RAR5, FMT_RAR, FMT_ISO, FMT_TAR] {
        if !list.contains(&id) {
            list.push(id);
        }
    }
    list
}

// ---------- 对外接口 ----------

/// 7z.dll 的版本号，例如 "24.09"；读不到时为空。
pub fn dll_version(path: &Path) -> String {
    #[cfg(windows)]
    {
        com::file_version(path).unwrap_or_default()
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        String::new()
    }
}

/// 解压时用几个线程。
#[derive(Clone, Debug)]
pub struct Tuning {
    /// 一个 zip 里的文件分给几个线程解压；None 表示自动：固态硬盘按 CPU 核数，其余 1 个。
    pub zip_threads: Option<usize>,
    /// 文件多时用几个线程关闭文件；0 表示不用。
    pub closers: usize,
    /// tar.gz 这类一步解压，不先写出 tar。
    pub tar_stream: bool,
}

impl Default for Tuning {
    fn default() -> Self {
        Self { zip_threads: None, closers: 4, tar_stream: true }
    }
}

/// 已加载的 7z.dll。
pub struct SevenZip {
    pub tuning: Tuning,
    #[cfg(windows)]
    create: com::CreateObjectFn,
}

impl SevenZip {
    /// 加载 7z.dll；不是 Windows、文件不存在或位数不符时返回 None。
    pub fn load(dll: &Path) -> Option<SevenZip> {
        #[cfg(windows)]
        {
            com::load(dll).map(|create| SevenZip { tuning: Tuning::default(), create })
        }
        #[cfg(not(windows))]
        {
            let _ = dll;
            None
        }
    }

    /// 找出正确密码。
    /// 1. 先不带密码打开：要了密码说明文件名也加密了，之后每个密码都重新打开一次来验证。
    /// 2. 能打开时，直接读每个文件的加密标记：都没加密就是无密码；有加密的，只拿最小的加密文件试。
    /// 3. 多个密码并行测试，结果仍按密码优先级取第一个正确的。
    /// 7z 先用缓存的密钥快速排除错误密码，只有通过预检的才交给 7z.dll 正式验证。
    pub fn find_password(&self, files: &[PathBuf], candidates: &[String], stop: &Arc<AtomicBool>, sink: &dyn Sink) -> ArchiveResult {
        #[cfg(windows)]
        {
            com::find_password(self.create, &Source::new(files), candidates, stop, sink)
        }
        #[cfg(not(windows))]
        {
            let _ = (files, candidates, stop, sink);
            ArchiveResult::fail_with(ResultKind::UnknownError, "只支持 Windows")
        }
    }

    /// 大的压缩包（最小的加密文件也不小于 min_size）：每个密码只试解开头一小段，返回第一个没出错的，用来直接解压、
    /// 顺带验证密码，省掉单独验证时整读一遍文件。没有这样的密码，或试开头分辨不出对错时返回 None。
    pub fn quick_candidate(
        &self,
        files: &[PathBuf],
        candidates: &[String],
        min_size: u64,
        stop: &Arc<AtomicBool>,
        sink: &dyn Sink,
    ) -> Option<String> {
        #[cfg(windows)]
        {
            com::quick_candidate(self.create, &Source::new(files), candidates, min_size, stop, sink)
        }
        #[cfg(not(windows))]
        {
            let _ = (files, candidates, min_size, stop, sink);
            None
        }
    }

    /// 解压全部文件到 out_dir。与 7z.exe x -aou 一致：重名的自动编号；
    /// 路径里的 ..、盘符等会被去掉，不会写到 out_dir 外面。
    /// 返回值的第二项是解出的文件里本身是压缩包的那些（按名字或文件开头判断），供递归解压直接使用。
    #[allow(clippy::too_many_arguments)]
    pub fn extract(
        &self,
        files: &[PathBuf],
        password: &str,
        out_dir: &Path,
        exclude_rules: &[String],
        code_page: Option<u32>,
        stop: Arc<AtomicBool>,
        sink: Arc<dyn Sink>,
    ) -> (ArchiveResult, Vec<PathBuf>) {
        #[cfg(windows)]
        {
            com::extract(self.create, &Source::new(files), password, out_dir, exclude_rules, code_page, stop, sink, &self.tuning)
        }
        #[cfg(not(windows))]
        {
            let _ = (files, password, out_dir, exclude_rules, code_page, stop, sink);
            (ArchiveResult::fail_with(ResultKind::UnknownError, "只支持 Windows"), Vec::new())
        }
    }
}

impl SevenZip {
    /// tar.gz、tar.xz 这类一步解压到 out_dir，不先把 tar 写到磁盘。
    /// 不是这类文件，或中途发现不能这样解压时返回 None（out_dir 里可能有解了一半的文件，要先清理）。
    pub fn extract_tar_stream(
        &self,
        file: &Path,
        out_dir: &Path,
        exclude_rules: &[String],
        stop: Arc<AtomicBool>,
        sink: Arc<dyn Sink>,
    ) -> Option<(ArchiveResult, Vec<PathBuf>)> {
        let name = file.file_name()?.to_string_lossy().to_lowercase();
        let tar = [".tar.gz", ".tgz", ".tar.xz", ".txz", ".tar.bz2", ".tbz", ".tbz2", ".tar.zst", ".tzst"].iter().any(|e| name.ends_with(e));
        if !tar || !self.tuning.tar_stream {
            return None;
        }
        #[cfg(windows)]
        {
            com::extract_tar_stream(self.create, &Source::new(&[file.to_path_buf()]), out_dir, exclude_rules, stop, sink, &self.tuning)
        }
        #[cfg(not(windows))]
        {
            let _ = (out_dir, exclude_rules, stop, sink);
            None
        }
    }
}

/// 并行测试密码。结果按候选顺序判定：排在最前面的、不是“密码错误”的结果就是最终结果，
/// 所以并行不会改变密码优先级，只是更快。所有线程都从最前面的密码开始往后取。
pub fn search(
    candidates: &[String],
    parallel: usize,
    stop: &AtomicBool,
    progress: &(dyn Fn(usize, usize) + Sync),
    probe: &(dyn Fn(&str) -> ArchiveResult + Sync),
) -> ArchiveResult {
    let n = candidates.len();
    if n == 0 {
        return ArchiveResult::fail(ResultKind::WrongPassword);
    }
    let next = AtomicUsize::new(0);
    let stop_at = AtomicUsize::new(n);
    let done = AtomicUsize::new(0);
    let results: Vec<Mutex<Option<ArchiveResult>>> = (0..n).map(|_| Mutex::new(None)).collect();
    progress(0, n);
    std::thread::scope(|s| {
        for _ in 0..parallel.clamp(1, n) {
            s.spawn(|| loop {
                if stop.load(Ordering::Relaxed) {
                    break;
                }
                let i = next.fetch_add(1, Ordering::SeqCst);
                if i >= stop_at.load(Ordering::SeqCst) {
                    break;
                }
                let r = probe(&candidates[i]);
                if r.kind != ResultKind::WrongPassword {
                    stop_at.fetch_min(i + 1, Ordering::SeqCst);
                }
                *results[i].lock().unwrap() = Some(r);
                progress(done.fetch_add(1, Ordering::Relaxed) + 1, n);
            });
        }
    });
    for (i, r) in results.into_iter().enumerate() {
        match r.into_inner().unwrap() {
            Some(r) if r.kind == ResultKind::WrongPassword => continue,
            Some(r) if r.is_success() => return ArchiveResult::success(Some(candidates[i].clone())),
            Some(r) => return r,
            None => return ArchiveResult::fail(if stop.load(Ordering::Relaxed) { ResultKind::UserStopped } else { ResultKind::WrongPassword }),
        }
    }
    ArchiveResult::fail(if stop.load(Ordering::Relaxed) { ResultKind::UserStopped } else { ResultKind::WrongPassword })
}

/// 7z 专用：按候选顺序一批一批地预检，算过的密钥直接取缓存，没算过的多线程一起算。
/// 只有通过预检的密码才交给 7z.dll 正式验证；第一个验证通过的就是结果，与逐个试的顺序一致。
pub fn search_with_keys(
    probe: &KeyProbe,
    candidates: &[String],
    parallel: usize,
    stop: &AtomicBool,
    sink: &dyn Sink,
    verify: &(dyn Fn(&str) -> ArchiveResult + Sync),
) -> ArchiveResult {
    let n = candidates.len();
    let cpus = std::thread::available_parallelism().map(|n| n.get()).unwrap_or(4);
    let batch = 16usize.max(cpus * 4);
    let result = (|| {
        let mut start = 0;
        while start < n {
            if stop.load(Ordering::Relaxed) {
                return ArchiveResult::fail(ResultKind::UserStopped);
            }
            let end = n.min(start + batch);
            sink.password_progress(start, n);
            let chunk = &candidates[start..end];
            let pass: Vec<AtomicBool> = (0..chunk.len()).map(|_| AtomicBool::new(false)).collect();
            let next = AtomicUsize::new(0);
            std::thread::scope(|s| {
                for _ in 0..cpus.min(chunk.len()) {
                    s.spawn(|| loop {
                        let i = next.fetch_add(1, Ordering::Relaxed);
                        if i >= chunk.len() || stop.load(Ordering::Relaxed) {
                            break;
                        }
                        let key = KEY_CACHE.get_key(&chunk[i], probe.cycles, &probe.salt);
                        pass[i].store(probe.may_match(&key), Ordering::Relaxed);
                    });
                }
            });
            if stop.load(Ordering::Relaxed) {
                return ArchiveResult::fail(ResultKind::UserStopped);
            }
            // 通过预检的少数密码一起交给 7z.dll 验证，再按原来的顺序取第一个
            let passed: Vec<String> = chunk.iter().zip(&pass).filter(|(_, p)| p.load(Ordering::Relaxed)).map(|(c, _)| c.clone()).collect();
            if !passed.is_empty() {
                let r = search(&passed, parallel, stop, &|_, _| {}, verify);
                if r.kind != ResultKind::WrongPassword {
                    return r;
                }
            }
            start = end;
        }
        sink.password_progress(n, n);
        ArchiveResult::fail(if stop.load(Ordering::Relaxed) { ResultKind::UserStopped } else { ResultKind::WrongPassword })
    })();
    KEY_CACHE.save();
    result
}

/// 从 7-Zip 的方法说明里读出解码字典大小，例如 "LZMA2:24 7zAES:19" 是 2^24，"v5:32m" 是 32 MB。
/// 读不出时返回 None。
pub fn parse_dictionary_size(method: &str) -> Option<u64> {
    let tokens: Vec<&str> = method.split([':', ' ', '\t']).filter(|t| !t.is_empty()).collect();
    let mut best: Option<u64> = None;
    let mut take = |v: u64| {
        if v > 0 && best.is_none_or(|b| v > b) {
            best = Some(v);
        }
    };
    for (i, t) in tokens.iter().enumerate() {
        let lower = t.to_ascii_lowercase();
        // 32m、64k、1g
        if lower.len() >= 2 {
            let (num, unit) = lower.split_at(lower.len() - 1);
            if let (Ok(n), Some(shift)) = (num.parse::<u64>(), match unit {
                "k" => Some(10),
                "m" => Some(20),
                "g" => Some(30),
                _ => None,
            }) {
                if n <= 1 << 20 {
                    take(n << shift);
                }
            }
        }
        // LZMA:24、LZMA2:26 是 2 的幂；PPMd 的 mem24 也是
        let pow = if lower == "lzma" || lower == "lzma2" {
            tokens.get(i + 1).and_then(|n| n.parse::<u32>().ok())
        } else {
            lower.strip_prefix("mem").and_then(|n| n.parse::<u32>().ok())
        };
        if let Some(p) = pow.filter(|p| (1..=40).contains(p)) {
            take(1u64 << p);
        }
    }
    best
}

/// 并行试密码时，每个任务各自有一个解码器，各占一份字典。字典很大时（例如 1 GB 的 rar5）减少并行数，
/// 让所有解码器加起来不超过约 1 GB（内存少的电脑是物理内存的 1/8）。字典大小未知时不限制。
pub fn memory_limited_parallelism(dictionary_size: Option<u64>) -> usize {
    let Some(dict) = dictionary_size.filter(|&d| d > 0) else { return usize::MAX };
    let total = total_memory().unwrap_or(8 << 30);
    let budget = (1u64 << 30).min(total / 8);
    ((budget / (dict + (16 << 20))) as usize).max(1)
}

fn total_memory() -> Option<u64> {
    #[cfg(windows)]
    {
        use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
        let mut m: MEMORYSTATUSEX = unsafe { std::mem::zeroed() };
        m.dwLength = std::mem::size_of::<MEMORYSTATUSEX>() as u32;
        if unsafe { GlobalMemoryStatusEx(&mut m) } != 0 {
            return Some(m.ullTotalPhys);
        }
        None
    }
    #[cfg(not(windows))]
    {
        None
    }
}

const RESERVED: &[&str] = &[
    "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2",
    "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
];

/// 把压缩包里的路径拆成安全的各级名字：去掉盘符、开头的斜杠、. 和 ..，替换 Windows 不允许的字符。
pub fn safe_parts(path: &str) -> Vec<String> {
    let mut out = Vec::new();
    for raw in path.split(['/', '\\']) {
        if raw.is_empty() || raw == "." || raw == ".." {
            continue;
        }
        let replaced: String = raw.chars().map(|c| if (c as u32) < 32 || "<>:\"/\\|?*".contains(c) { '_' } else { c }).collect();
        let mut name = replaced.trim_end_matches([' ', '.']).to_string();
        if name.is_empty() {
            name = "_".into();
        }
        let stem = name.split('.').next().unwrap_or("");
        if RESERVED.iter().any(|r| r.eq_ignore_ascii_case(stem)) {
            name = format!("_{name}");
        }
        out.push(name);
    }
    out
}

/// 排除规则：与 -xr! 相同，规则不含路径时任何一层的名字匹配都排除（排除文件夹就连同里面的内容）。
fn wildcard_regex(rule: &str) -> Option<Regex> {
    let escaped = regex::escape(&rule.trim().replace('/', "\\"));
    let pattern = format!("(?i)^{}$", escaped.replace(r"\*", ".*").replace(r"\?", "."));
    Regex::new(&pattern).ok()
}

pub(crate) fn excluded(rules: &[Regex], parts: &[String]) -> bool {
    let joined = parts.join("\\");
    rules.iter().any(|rx| parts.iter().any(|p| rx.is_match(p)) || rx.is_match(&joined))
}

/// 按文件名判断是否符合跳过规则，用于压缩包本身。
pub(crate) fn name_excluded(rules: &[Regex], file: &Path) -> bool {
    let name = file.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default();
    !name.is_empty() && rules.iter().any(|rx| rx.is_match(&name))
}

pub(crate) fn compile_rules(rules: &[String]) -> Vec<Regex> {
    rules.iter().filter(|r| !r.trim().is_empty()).filter_map(|r| wildcard_regex(r)).collect()
}

/// 7-Zip 解压一项后的结果码。
pub(crate) mod op {
    pub const OK: i32 = 0;
    pub const UNSUPPORTED_METHOD: i32 = 1;
    pub const DATA_ERROR: i32 = 2;
    pub const CRC_ERROR: i32 = 3;
    pub const UNAVAILABLE: i32 = 4;
    pub const UNEXPECTED_END: i32 = 5;
    pub const DATA_AFTER_END: i32 = 6;
    pub const IS_NOT_ARC: i32 = 7;
    pub const HEADERS_ERROR: i32 = 8;
    pub const WRONG_PASSWORD: i32 = 9;
}

/// 解压出错时，第一个出错的项变成给用户看的结果。
pub(crate) fn map_error(code: i32, encrypted: bool, path: &str) -> ArchiveResult {
    use op::*;
    match code {
        WRONG_PASSWORD => ArchiveResult::fail(ResultKind::WrongPassword),
        DATA_ERROR | CRC_ERROR if encrypted => ArchiveResult::fail(ResultKind::WrongPassword),
        UNSUPPORTED_METHOD => ArchiveResult::fail_with(ResultKind::UnknownError, "7-Zip 不支持这个压缩包的压缩或加密方式"),
        UNAVAILABLE => ArchiveResult::fail(ResultKind::MissingVolume),
        DATA_AFTER_END => ArchiveResult::fail_with(ResultKind::Warning, "压缩包末尾有多余的数据"),
        UNEXPECTED_END => ArchiveResult::fail_with(ResultKind::UnknownError, "压缩包不完整"),
        CRC_ERROR => ArchiveResult::fail_with(ResultKind::UnknownError, format!("CRC 校验失败：{path}")),
        DATA_ERROR => ArchiveResult::fail_with(ResultKind::UnknownError, format!("数据错误：{path}")),
        IS_NOT_ARC | HEADERS_ERROR => ArchiveResult::fail_with(ResultKind::UnknownError, "压缩包头部损坏"),
        _ => ArchiveResult::fail_with(ResultKind::UnknownError, format!("解压出错（{code}）：{path}")),
    }
}

#[cfg(windows)]
mod com;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dictionary() {
        assert_eq!(parse_dictionary_size("LZMA2:24 7zAES:19"), Some(1 << 24));
        assert_eq!(parse_dictionary_size("v5:32m:AES"), Some(32 << 20));
        assert_eq!(parse_dictionary_size("LZMA:1536m"), Some(1536 << 20));
        assert_eq!(parse_dictionary_size("PPMD:o6:mem24"), Some(1 << 24));
        assert_eq!(parse_dictionary_size("Deflate"), None);
        assert_eq!(memory_limited_parallelism(None), usize::MAX);
        assert!(memory_limited_parallelism(Some(1 << 30)) >= 1);
        assert!(memory_limited_parallelism(Some(1 << 20)) > 8);
    }

    #[test]
    fn safe_paths() {
        assert_eq!(safe_parts("../a/./b"), vec!["a", "b"]);
        assert_eq!(safe_parts("C:\\x\\con.txt"), vec!["C_", "x", "_con.txt"]);
        assert_eq!(safe_parts("a?b /c. "), vec!["a_b", "c"]);
        assert!(safe_parts("").is_empty());
    }

    #[test]
    fn rules() {
        let r = compile_rules(&["*.txt".into(), "sub".into()]);
        assert!(excluded(&r, &["a".into(), "x.TXT".into()]));
        assert!(excluded(&r, &["sub".into(), "y.bin".into()]));
        assert!(!excluded(&r, &["a".into(), "y.bin".into()]));
        let r = compile_rules(&["营销.zip".into(), "*广告*".into()]);
        assert!(name_excluded(&r, Path::new("d/营销.ZIP")));
        assert!(name_excluded(&r, Path::new("d/看广告.7z")));
        assert!(!name_excluded(&r, Path::new("d/资源.zip")));
    }

    #[test]
    fn search_keeps_priority() {
        let c: Vec<String> = (0..200).map(|i| i.to_string()).collect();
        let stop = AtomicBool::new(false);
        let r = search(&c, 8, &stop, &|_, _| {}, &|pw| {
            let n: usize = pw.parse().unwrap();
            std::thread::sleep(std::time::Duration::from_millis((200 - n as u64) % 7));
            if n == 37 || n == 120 { ArchiveResult::success(None) } else { ArchiveResult::fail(ResultKind::WrongPassword) }
        });
        assert_eq!(r.password.as_deref(), Some("37"));
        // 致命错误同样按顺序生效
        let r = search(&c, 8, &stop, &|_, _| {}, &|pw| match pw {
            "5" => ArchiveResult::fail_with(ResultKind::UnknownError, "x"),
            "9" => ArchiveResult::success(None),
            _ => ArchiveResult::fail(ResultKind::WrongPassword),
        });
        assert_eq!(r.kind, ResultKind::UnknownError);
        let stop = AtomicBool::new(true);
        let r = search(&c, 4, &stop, &|_, _| {}, &|_| ArchiveResult::fail(ResultKind::WrongPassword));
        assert_eq!(r.kind, ResultKind::UserStopped);
    }

    #[test]
    fn concat_reader() {
        let dir = std::env::temp_dir().join(format!("bu-concat-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let a = dir.join("a.001");
        let b = dir.join("a.002");
        std::fs::write(&a, b"hello ").unwrap();
        std::fs::write(&b, b"world").unwrap();
        let mut r = ConcatReader::new(&[a, b]).unwrap();
        let mut s = String::new();
        r.read_to_string(&mut s).unwrap();
        assert_eq!(s, "hello world");
        r.seek(SeekFrom::Start(4)).unwrap();
        let mut buf = [0u8; 4];
        r.read_exact(&mut buf).unwrap();
        assert_eq!(&buf, b"o wo");
        let _ = std::fs::remove_dir_all(dir);
    }
}
