//! 监视文件夹：有新文件出现时，等文件大小稳定、且没有被其他程序占用（即下载或复制完成）后，再交给任务引擎。
//! 整个文件夹移进来时，系统只报告这个文件夹本身，所以要自己展开里面的文件。
//! 本程序自己解压、移动产生的文件会被忽略，避免重复处理。

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use notify::{Event, EventKind, RecursiveMode, Watcher};

use crate::collector;
use crate::engine::{Engine, TaskSource};
use crate::fileops::path_key;
use crate::models::{ArchiveMode, TEMP_FOLDER_PREFIX};
use crate::naming::{self, natural_path_cmp};
use crate::volumes::{self, VolumeState};

struct Pending {
    path: PathBuf,
    size: Option<u64>,
    stable: u32,
    /// 什么时候写入完成的。分卷写完后还要等齐其余的。
    settled: Option<Instant>,
    /// 上次看分卷是否齐了的时间。
    checked: Option<Instant>,
}

impl Pending {
    fn new(path: PathBuf) -> Self {
        Self { path, size: None, stable: 0, settled: None, checked: None }
    }
}

/// 分卷没齐时，这么久没有新的分卷就不再等。
const VOLUME_WAIT: Duration = Duration::from_secs(600);

fn is_volume(path: &Path) -> bool {
    path.file_name().is_some_and(|n| naming::is_volume_name(&n.to_string_lossy()))
}

/// 等待展开的文件夹。
struct PendingDir {
    path: PathBuf,
    /// 已经等过一轮。本程序自己解压出的文件夹也会触发事件，等一轮让引擎先记下它，就能整个跳过。
    waited: bool,
}

struct Shared {
    /// 需要同时锁 dirs 和 pending 时，先锁 dirs。
    dirs: Mutex<HashMap<String, PendingDir>>,
    pending: Mutex<HashMap<String, Pending>>,
    handled: Mutex<HashMap<String, Instant>>,
}

impl Shared {
    fn add_file(&self, path: PathBuf) {
        let mut pending = self.pending.lock().unwrap();
        let e = pending.entry(path_key(&path)).or_insert_with(|| Pending::new(path));
        e.stable = 0;
        e.settled = None;
        e.checked = None;
    }

    fn add_dir(&self, path: PathBuf) {
        self.dirs.lock().unwrap().entry(path_key(&path)).or_insert(PendingDir { path, waited: false });
    }
}

/// 监视若干文件夹（含各级子文件夹）。丢弃时停止监视。
pub struct FolderWatcher {
    _watchers: Vec<notify::RecommendedWatcher>,
    shared: Arc<Shared>,
    /// 监视中的文件夹。
    folders: Vec<String>,
    alive: Arc<AtomicBool>,
}

impl Drop for FolderWatcher {
    fn drop(&mut self) {
        self.alive.store(false, Ordering::SeqCst);
    }
}

fn ignored(path: &Path) -> bool {
    let s = path.to_string_lossy();
    let sep = std::path::MAIN_SEPARATOR;
    if s.contains(&format!("{sep}{TEMP_FOLDER_PREFIX}")) {
        return true;
    }
    path.file_name().is_some_and(|n| is_download_temp(&n.to_string_lossy()))
}

/// 浏览器和下载工具下载中的临时文件。
fn is_download_temp(name: &str) -> bool {
    let name = name.to_lowercase();
    [
        ".crdownload", ".part", ".tmp", ".download", ".opdownload", ".downloading", ".aria2", ".xltd", ".td", ".!ut", ".!qb", ".bc!",
    ]
    .iter()
    .any(|e| name.ends_with(e))
}

fn can_open_exclusive(path: &Path) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        std::fs::OpenOptions::new().read(true).share_mode(0).open(path).is_ok()
    }
    #[cfg(not(windows))]
    {
        std::fs::File::open(path).is_ok()
    }
}

impl FolderWatcher {
    /// 开始监视；无法监视的文件夹通过 on_error 报告。
    pub fn start(folders: &[PathBuf], engine: Engine, interval: Duration, stable_checks: u32, on_error: impl Fn(String) + Send + Sync + 'static) -> Option<FolderWatcher> {
        let shared = Arc::new(Shared { dirs: Mutex::new(HashMap::new()), pending: Mutex::new(HashMap::new()), handled: Mutex::new(HashMap::new()) });
        let on_error = Arc::new(on_error);
        let mut watchers = Vec::new();
        let mut watched = Vec::new();
        let mut seen = std::collections::HashSet::new();
        for folder in folders.iter().filter(|f| f.is_dir()) {
            if !seen.insert(path_key(folder)) {
                continue;
            }
            let sh = shared.clone();
            let err = on_error.clone();
            let name = folder.display().to_string();
            let handler = move |res: notify::Result<Event>| match res {
                Ok(ev) => {
                    if !matches!(ev.kind, EventKind::Create(_) | EventKind::Modify(_)) {
                        return;
                    }
                    for p in ev.paths {
                        if ignored(&p) {
                            continue;
                        }
                        if p.is_file() {
                            sh.add_file(p);
                        } else if matches!(ev.kind, EventKind::Create(_)) && p.is_dir() {
                            sh.add_dir(p);
                        }
                    }
                }
                Err(e) => err(format!("监视文件夹出错：{name}，{e}")),
            };
            match notify::recommended_watcher(handler) {
                Ok(mut w) => match w.watch(folder, RecursiveMode::Recursive) {
                    Ok(()) => {
                        watchers.push(w);
                        watched.push(path_key(folder));
                    }
                    Err(e) => on_error(format!("无法监视文件夹：{}，{e}", folder.display())),
                },
                Err(e) => on_error(format!("无法监视文件夹：{}，{e}", folder.display())),
            }
        }
        if watchers.is_empty() {
            return None;
        }
        let alive = Arc::new(AtomicBool::new(true));
        let a = alive.clone();
        let sh = shared.clone();
        std::thread::Builder::new()
            .name("watcher".into())
            .spawn(move || {
                while a.load(Ordering::SeqCst) {
                    std::thread::sleep(interval);
                    if !a.load(Ordering::SeqCst) {
                        break;
                    }
                    check(&sh, &engine, stable_checks);
                }
            })
            .ok()?;
        Some(FolderWatcher { _watchers: watchers, shared, folders: watched, alive })
    }

    /// 处理里面原来就有的压缩包（含各级子文件夹），同样等写入完成才处理。不在监视范围内的路径忽略。
    pub fn scan(&self, paths: &[PathBuf]) {
        for p in paths {
            let key = path_key(p);
            let inside = self.folders.iter().any(|f| Path::new(&key).starts_with(f));
            if !inside || ignored(p) {
                continue;
            }
            if p.is_dir() {
                self.shared.add_dir(p.clone());
            } else if p.is_file() {
                self.shared.add_file(p.clone());
            }
        }
    }

    /// 取出还没处理的路径。改动监视列表要换新的监视器，用 scan 交给新的，不会漏掉。
    pub fn take_unfinished(&self) -> Vec<PathBuf> {
        let mut dirs = self.shared.dirs.lock().unwrap();
        let mut pending = self.shared.pending.lock().unwrap();
        dirs.drain().map(|(_, d)| d.path).chain(pending.drain().map(|(_, p)| p.path)).collect()
    }
}

/// 展开等过一轮的文件夹，里面的文件加入等待。
fn expand_dirs(shared: &Shared, engine: &Engine) {
    let mut ready = Vec::new();
    for d in shared.dirs.lock().unwrap().values_mut() {
        if d.waited {
            ready.push(d.path.clone());
        }
        d.waited = true;
    }
    if ready.is_empty() {
        return;
    }
    // 文件夹很大时展开要一会儿，这期间不占锁，否则收不到新文件的通知；
    // 展开完才从 dirs 移除，take_unfinished 不会漏掉正在展开的
    let fresh: Vec<PathBuf> = ready.iter().filter(|d| !engine.is_recently_touched(d)).cloned().collect();
    let files = collector::expand_paths(&fresh);
    let mut dirs = shared.dirs.lock().unwrap();
    let mut pending = shared.pending.lock().unwrap();
    for f in files.into_iter().filter(|f| !ignored(f)) {
        pending.entry(path_key(&f)).or_insert_with(|| Pending::new(f));
    }
    for d in &ready {
        dirs.remove(&path_key(d));
    }
}

/// 文件夹里最近还有没有别的文件在下载。
fn downloading_nearby(file: &Path) -> bool {
    let Some(rd) = file.parent().and_then(|d| std::fs::read_dir(d).ok()) else { return false };
    rd.flatten().any(|e| {
        is_download_temp(&e.file_name().to_string_lossy())
            && e.metadata().and_then(|m| m.modified()).ok().and_then(|t| t.elapsed().ok()).is_none_or(|t| t < VOLUME_WAIT)
    })
}

/// 检查等待中的文件，写入完成的交给任务引擎；分卷等齐了再交。
fn check(shared: &Shared, engine: &Engine, stable_checks: u32) {
    expand_dirs(shared, engine);
    let mut settled: Vec<PathBuf> = Vec::new();
    {
        let mut pending = shared.pending.lock().unwrap();
        let mut handled = shared.handled.lock().unwrap();
        handled.retain(|_, t| t.elapsed() < Duration::from_secs(600));
        pending.retain(|key, p| {
            let Ok(meta) = std::fs::metadata(&p.path) else { return false };
            let size = meta.len();
            p.stable = if p.size == Some(size) { p.stable + 1 } else { 0 };
            p.size = Some(size);
            if p.stable == 0 {
                p.settled = None;
                p.checked = None;
            }
            if p.settled.is_none() {
                if p.stable < stable_checks {
                    return true;
                }
                if engine.is_recently_touched(&p.path) || handled.get(key).is_some_and(|t| t.elapsed() < Duration::from_secs(300)) {
                    return false;
                }
                // aria2 下载时直接用正式的文件名，旁边放一个同名的 .aria2，下完才删掉
                let mut control = p.path.clone().into_os_string();
                control.push(".aria2");
                if !can_open_exclusive(&p.path) || Path::new(&control).exists() {
                    // 还在被占用：过一会儿再试，不要频繁地去抢着打开
                    p.stable = 0;
                    return true;
                }
                p.settled = Some(Instant::now());
            }
            if p.checked.is_none_or(|t| t.elapsed() >= Duration::from_secs(1)) {
                p.checked = Some(Instant::now());
                settled.push(p.path.clone());
            }
            true
        });
    }
    if settled.is_empty() {
        return;
    }
    // 看分卷要读文件，不占锁
    let volumes: Vec<PathBuf> = settled.iter().filter(|p| is_volume(p)).cloned().collect();
    let groups: Vec<(Vec<PathBuf>, VolumeState)> =
        collector::group(&volumes).into_iter().map(|g| { let s = volumes::state(&g.members); (g.members, s) }).collect();
    let busy: Vec<bool> = groups.iter().map(|(m, s)| *s != VolumeState::Complete && downloading_nearby(&m[0])).collect();

    let mut ready: Vec<PathBuf> = Vec::new();
    {
        let mut pending = shared.pending.lock().unwrap();
        let mut handled = shared.handled.lock().unwrap();
        let mut taken: Vec<String> = Vec::new();
        for p in settled.into_iter().filter(|p| !is_volume(p)) {
            taken.push(path_key(&p));
            ready.push(p);
        }
        for ((members, state), busy) in groups.into_iter().zip(busy) {
            let keys: Vec<String> = members.iter().map(|p| path_key(p)).collect();
            let waiting: Vec<Option<Instant>> = keys.iter().filter_map(|k| pending.get(k)).map(|p| p.settled).collect();
            // 还有分卷没写完
            if waiting.iter().any(|t| t.is_none()) {
                continue;
            }
            // 很久没有新的分卷，也没有在下载的：照常处理，让用户看到缺少分卷
            let quiet = !busy && waiting.iter().flatten().all(|t| t.elapsed() >= VOLUME_WAIT);
            if state == VolumeState::Complete || quiet {
                taken.extend(keys);
                ready.push(members[0].clone());
            }
        }
        for k in taken {
            pending.remove(&k);
            handled.insert(k, Instant::now());
        }
    }
    if !ready.is_empty() {
        ready.sort_by(|a, b| natural_path_cmp(a, b));
        engine.enqueue(ready, TaskSource::Watch, ArchiveMode::Extract);
    }
}
