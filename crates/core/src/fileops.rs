//! 文件与文件夹操作的通用方法，以及程序数据目录。

use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use crate::models::APP_NAME;

/// 绝对路径（不解析符号链接），与 .NET 的 Path.GetFullPath 相同。
pub fn full_path(p: &Path) -> PathBuf {
    std::path::absolute(p).unwrap_or_else(|_| p.to_path_buf())
}

/// 用来比较路径的键：绝对路径、去掉末尾分隔符、不分大小写（Windows 的规则）。
pub fn path_key(p: &Path) -> String {
    let s = full_path(p).to_string_lossy().to_string();
    let s = s.trim_end_matches(['\\', '/']);
    s.to_lowercase()
}

pub fn path_eq(a: &Path, b: &Path) -> bool {
    path_key(a) == path_key(b)
}

pub fn exists(p: &Path) -> bool {
    fs::symlink_metadata(p).is_ok()
}

/// child 是否位于 parent 之内或与其相同。
pub fn is_sub_path(parent: &Path, child: &Path) -> bool {
    let sep = std::path::MAIN_SEPARATOR;
    let p = format!("{}{sep}", path_key(parent));
    let c = format!("{}{sep}", path_key(child));
    c.starts_with(&p)
}

const INVALID_NAME_CHARS: &[char] = &['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

/// 规范化要新建的文件夹名称。Windows 会去掉名称两端的空格和末尾的点，
/// 旧版因此多次出现找不到目标文件夹的问题，这里在创建前就处理掉。
pub fn sanitize_folder_name(name: &str) -> String {
    let cleaned: String = name.chars().map(|c| if (c as u32) < 32 || INVALID_NAME_CHARS.contains(&c) { '_' } else { c }).collect();
    let cleaned = cleaned.trim().trim_end_matches(['.', ' ']).trim();
    if cleaned.is_empty() { "解压结果".to_string() } else { cleaned.to_string() }
}

/// 文件名拆成主名和扩展名（扩展名含点）；以点开头的名字没有扩展名。
pub fn split_ext(name: &str) -> (&str, &str) {
    match name.rfind('.') {
        Some(i) if i > 0 => (&name[..i], &name[i..]),
        _ => (name, ""),
    }
}

/// 按 Windows 的方式生成不重名的名称：name (1).ext、name (2).ext。
pub fn unique_name(dir: &Path, name: &str, is_dir: bool) -> String {
    if !exists(&dir.join(name)) {
        return name.to_string();
    }
    let (title, ext) = if is_dir { (name, "") } else { split_ext(name) };
    (1..)
        .map(|i| format!("{title} ({i}){ext}"))
        .find(|c| !exists(&dir.join(c)))
        .unwrap()
}

fn file_name_of(p: &Path) -> String {
    p.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default()
}

/// 移动文件或文件夹到目标文件夹内，重名时自动编号，返回新路径。
pub fn move_into(source: &Path, target_dir: &Path) -> io::Result<PathBuf> {
    fs::create_dir_all(target_dir)?;
    let is_dir = source.is_dir();
    let name = unique_name(target_dir, &file_name_of(source), is_dir);
    let dest = target_dir.join(name);
    move_path(source, &dest)?;
    Ok(dest)
}

/// 移动；跨盘时改为复制后删除。
pub fn move_path(source: &Path, dest: &Path) -> io::Result<()> {
    match fs::rename(source, dest) {
        Ok(()) => Ok(()),
        Err(e) if is_cross_device(&e) => {
            if source.is_dir() {
                copy_dir(source, dest)?;
                fs::remove_dir_all(source)
            } else {
                fs::copy(source, dest)?;
                fs::remove_file(source)
            }
        }
        Err(e) => Err(e),
    }
}

fn is_cross_device(e: &io::Error) -> bool {
    // Windows：ERROR_NOT_SAME_DEVICE = 17；Unix：EXDEV = 18
    matches!(e.raw_os_error(), Some(17) | Some(18)) || e.kind() == io::ErrorKind::CrossesDevices
}

fn copy_dir(source: &Path, dest: &Path) -> io::Result<()> {
    fs::create_dir_all(dest)?;
    for entry in fs::read_dir(source)? {
        let entry = entry?;
        let to = dest.join(entry.file_name());
        if entry.file_type()?.is_dir() {
            copy_dir(&entry.path(), &to)?;
        } else {
            fs::copy(entry.path(), to)?;
        }
    }
    Ok(())
}

fn clear_readonly(p: &Path) {
    if let Ok(meta) = fs::metadata(p) {
        let mut perm = meta.permissions();
        if perm.readonly() {
            #[allow(clippy::permissions_set_readonly_false)]
            perm.set_readonly(false);
            let _ = fs::set_permissions(p, perm);
        }
    }
}

/// 永久删除文件或文件夹，只读的也删。
pub fn delete_path(p: &Path) -> io::Result<()> {
    if p.is_dir() {
        for entry in walk_files(p) {
            clear_readonly(&entry);
        }
        fs::remove_dir_all(p)
    } else if exists(p) {
        clear_readonly(p);
        fs::remove_file(p)
    } else {
        Ok(())
    }
}

/// 递归列出文件夹里的全部文件（不含文件夹）；读不了的子文件夹跳过。
pub fn walk_files(dir: &Path) -> Vec<PathBuf> {
    let mut out = Vec::new();
    let mut stack = vec![dir.to_path_buf()];
    while let Some(d) = stack.pop() {
        let Ok(rd) = fs::read_dir(&d) else { continue };
        for e in rd.flatten() {
            match e.file_type() {
                Ok(t) if t.is_dir() => stack.push(e.path()),
                Ok(_) => out.push(e.path()),
                Err(_) => {}
            }
        }
    }
    out
}

/// 文件的总大小；文件夹算里面全部文件。
pub fn total_size(paths: &[PathBuf]) -> u64 {
    let size = |p: &Path| fs::metadata(p).map_or(0, |m| m.len());
    paths.iter().map(|p| if p.is_dir() { walk_files(p).iter().map(|f| size(f)).sum() } else { size(p) }).sum()
}

/// 文件夹的直接子项（文件和文件夹）。
pub fn children(dir: &Path) -> io::Result<Vec<PathBuf>> {
    Ok(fs::read_dir(dir)?.flatten().map(|e| e.path()).collect())
}

/// 删除文件夹内所有空的子文件夹，自底向上。
pub fn delete_empty_subfolders(dir: &Path) {
    let Ok(list) = children(dir) else { return };
    for sub in list.into_iter().filter(|p| p.is_dir()) {
        delete_empty_subfolders(&sub);
        if children(&sub).map(|c| c.is_empty()).unwrap_or(false) {
            let _ = fs::remove_dir(&sub);
        }
    }
}

/// 这个位置能否移到回收站。网络位置和 U 盘这类可移动磁盘没有回收站，
/// 系统会直接永久删除，所以调用方应保留文件。
pub fn has_recycle_bin(p: &Path) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::GetDriveTypeW;
        let full = full_path(p);
        let s = full.to_string_lossy();
        if s.starts_with(r"\\") && !s.starts_with(r"\\?\") {
            return false;
        }
        let Some(root) = full.components().next() else { return false };
        let mut root: Vec<u16> = Path::new(root.as_os_str()).as_os_str().encode_wide().collect();
        if !root.ends_with(&[b'\\' as u16]) {
            root.push(b'\\' as u16);
        }
        root.push(0);
        // DRIVE_FIXED = 3
        unsafe { GetDriveTypeW(root.as_ptr()) == 3 }
    }
    #[cfg(not(windows))]
    {
        let _ = p;
        true
    }
}

/// 一次调用把多个文件移到回收站（例如一组分卷），比逐个调用快得多。非 Windows 平台直接删除。
pub fn delete_to_recycle_bin(paths: &[PathBuf]) -> io::Result<()> {
    let list: Vec<PathBuf> = paths.iter().filter(|p| exists(p)).map(|p| full_path(p)).collect();
    if list.is_empty() {
        return Ok(());
    }
    #[cfg(windows)]
    {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::UI::Shell::{
            SHFileOperationW, FOF_ALLOWUNDO, FOF_NOCONFIRMATION, FOF_NOERRORUI, FOF_SILENT, FO_DELETE, SHFILEOPSTRUCTW,
        };
        // 多个路径用 \0 分隔，最后以两个 \0 结束
        let mut from: Vec<u16> = Vec::new();
        for p in &list {
            from.extend(p.as_os_str().encode_wide());
            from.push(0);
        }
        from.push(0);
        let mut op: SHFILEOPSTRUCTW = unsafe { std::mem::zeroed() };
        op.wFunc = FO_DELETE;
        op.pFrom = from.as_ptr();
        op.fFlags = (FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT) as u16;
        let code = unsafe { SHFileOperationW(&mut op) };
        if code != 0 {
            if let Some(left) = list.iter().find(|p| exists(p)) {
                return Err(io::Error::other(format!("无法将文件移到回收站：{}，错误码 {code}", left.display())));
            }
        }
        Ok(())
    }
    #[cfg(not(windows))]
    {
        for p in &list {
            delete_path(p)?;
        }
        Ok(())
    }
}

/// 在单独的线程里移到回收站，最多等 timeout；stop 变为 true 时也不再等。
/// 移到回收站时系统会调用这类文件的外壳插件（例如 PDF 阅读器的缩略图、属性插件），
/// 扩展名被改过的压缩包可能让插件卡住，这里不能让整个任务跟着卡住。
/// 超时或停止时返回 TimedOut / Interrupted，那个线程留在后台自己结束。
pub fn delete_to_recycle_bin_with_timeout(paths: &[PathBuf], timeout: std::time::Duration, stop: &std::sync::atomic::AtomicBool) -> io::Result<()> {
    use std::sync::atomic::Ordering;
    use std::sync::mpsc;
    use std::time::{Duration, Instant};
    let list = paths.to_vec();
    let (tx, rx) = mpsc::channel();
    std::thread::Builder::new()
        .name("recycle".into())
        .spawn(move || {
            #[cfg(windows)]
            let com = {
                use windows_sys::Win32::System::Com::{CoInitializeEx, COINIT_APARTMENTTHREADED, COINIT_DISABLE_OLE1DDE};
                // 调用外壳接口的线程需要先初始化 COM（单线程套间）
                unsafe { CoInitializeEx(std::ptr::null(), (COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE) as u32) >= 0 }
            };
            let r = delete_to_recycle_bin(&list);
            #[cfg(windows)]
            if com {
                unsafe { windows_sys::Win32::System::Com::CoUninitialize() };
            }
            let _ = tx.send(r);
        })?;
    let start = Instant::now();
    loop {
        match rx.recv_timeout(Duration::from_millis(100)) {
            Ok(r) => return r,
            Err(mpsc::RecvTimeoutError::Disconnected) => return Err(io::Error::other("移到回收站的线程意外退出")),
            Err(mpsc::RecvTimeoutError::Timeout) => {}
        }
        if stop.load(Ordering::Relaxed) {
            return Err(io::Error::new(io::ErrorKind::Interrupted, "已停止"));
        }
        if start.elapsed() >= timeout {
            return Err(io::Error::new(io::ErrorKind::TimedOut, "系统处理超时"));
        }
    }
}

/// 程序数据目录。默认放在程序目录的 data 下；不可写时改用 %LOCALAPPDATA%\BetterUnzip。
#[derive(Clone, Debug)]
pub struct AppPaths {
    pub data_dir: PathBuf,
}

impl AppPaths {
    pub fn new(data_dir: PathBuf) -> Self {
        let _ = fs::create_dir_all(&data_dir);
        Self { data_dir }
    }

    pub fn settings_file(&self) -> PathBuf {
        self.data_dir.join("settings.json")
    }
    pub fn password_file(&self) -> PathBuf {
        self.data_dir.join("passwords.json")
    }
    pub fn history_file(&self) -> PathBuf {
        self.data_dir.join("history.jsonl")
    }
    pub fn backup_dir(&self) -> PathBuf {
        self.data_dir.join("backup")
    }
    pub fn log_file(&self) -> PathBuf {
        self.data_dir.join("error.log")
    }
    pub fn key_cache_file(&self) -> PathBuf {
        self.data_dir.join("7z-keys.txt")
    }
    /// exe 自带的 7-Zip 释放到这里。
    pub fn seven_zip_dir(&self) -> PathBuf {
        self.data_dir.join("7-Zip")
    }

    pub fn create_default() -> Self {
        let app_dir = std::env::current_exe()
            .ok()
            .and_then(|p| p.parent().map(Path::to_path_buf))
            .unwrap_or_else(|| PathBuf::from("."));
        if is_writable(&app_dir) {
            return Self::new(app_dir.join("data"));
        }
        let local = std::env::var_os("LOCALAPPDATA").map(PathBuf::from).unwrap_or_else(std::env::temp_dir);
        Self::new(local.join(APP_NAME))
    }
}

fn is_writable(dir: &Path) -> bool {
    let probe = dir.join(format!(".write-test-{}", std::process::id()));
    match fs::write(&probe, b"") {
        Ok(()) => {
            let _ = fs::remove_file(&probe);
            true
        }
        Err(_) => false,
    }
}

/// 让文件的内容与 content 一致：已经一致就不写；不一致时先写临时文件再替换。
pub fn ensure_file(path: &Path, content: &[u8]) -> io::Result<()> {
    if fs::read(path).is_ok_and(|old| old == content) {
        return Ok(());
    }
    if let Some(dir) = path.parent() {
        fs::create_dir_all(dir)?;
    }
    let temp = path.with_extension(format!("{}.tmp", std::process::id()));
    let done = fs::write(&temp, content).and_then(|()| fs::rename(&temp, path));
    if done.is_err() {
        let _ = fs::remove_file(&temp);
    }
    done
}

/// 写入 JSON：先写临时文件再替换，避免断电或崩溃导致文件损坏。
pub fn write_json_atomic<T: serde::Serialize>(path: &Path, value: &T) -> io::Result<()> {
    if let Some(dir) = path.parent() {
        fs::create_dir_all(dir)?;
    }
    let temp = path.with_extension("json.tmp");
    let data = serde_json::to_vec_pretty(value).map_err(io::Error::other)?;
    {
        use std::io::Write;
        let mut f = fs::File::create(&temp)?;
        f.write_all(&data)?;
        f.sync_all()?;
    }
    fs::rename(&temp, path)
}

/// 读取 JSON；文件损坏时保留一份副本，避免下次保存覆盖掉可人工恢复的数据。
pub fn read_json<T: serde::de::DeserializeOwned>(path: &Path) -> Option<T> {
    let bytes = fs::read(path).ok()?;
    let bytes = bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(&bytes);
    match serde_json::from_slice(bytes) {
        Ok(v) => Some(v),
        Err(_) => {
            let stamp = chrono::Local::now().format("%Y%m%d%H%M%S");
            let _ = fs::copy(path, format!("{}.broken-{stamp}", path.display()));
            None
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names() {
        assert_eq!(sanitize_folder_name("  a.b.  "), "a.b");
        assert_eq!(sanitize_folder_name("a:b"), "a_b");
        assert_eq!(sanitize_folder_name(" . "), "解压结果");
        assert_eq!(split_ext("a.tar.gz"), ("a.tar", ".gz"));
        assert_eq!(split_ext(".hidden"), (".hidden", ""));
    }

    #[test]
    fn recycle_with_timeout() {
        use std::sync::atomic::AtomicBool;
        let stop = AtomicBool::new(false);
        // 没有要删的文件时直接成功
        assert!(delete_to_recycle_bin_with_timeout(&[PathBuf::from("不存在的文件-bu-test")], std::time::Duration::from_secs(5), &stop).is_ok());
    }
}
