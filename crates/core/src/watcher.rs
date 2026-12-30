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
use crate::naming::natural_path_cmp;

struct Pending {
    path: PathBuf,
    size: Option<u64>,
    stable: u32,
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
        let e = pending.entry(path_key(&path)).or_insert(Pending { path, size: None, stable: 0 });
        e.stable = 0;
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
    let name = path.file_name().map(|n| n.to_string_lossy().to_lowercase()).unwrap_or_default();
    // 浏览器下载中的临时文件
    [".crdownload", ".part", ".tmp", ".download"].iter().any(|e| name.ends_with(e))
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
        pending.entry(path_key(&f)).or_insert(Pending { path: f, size: None, stable: 0 });
    }
    for d in &ready {
        dirs.remove(&path_key(d));
    }
}

/// 检查等待中的文件，写入完成的交给任务引擎。
fn check(shared: &Shared, engine: &Engine, stable_checks: u32) {
    expand_dirs(shared, engine);
    let mut ready = Vec::new();
    {
        let mut pending = shared.pending.lock().unwrap();
        let mut handled = shared.handled.lock().unwrap();
        handled.retain(|_, t| t.elapsed() < Duration::from_secs(600));
        pending.retain(|key, p| {
            let Ok(meta) = std::fs::metadata(&p.path) else { return false };
            let size = meta.len();
            p.stable = if p.size == Some(size) { p.stable + 1 } else { 0 };
            p.size = Some(size);
            if p.stable < stable_checks || !can_open_exclusive(&p.path) {
                return true;
            }
            if engine.is_recently_touched(&p.path) {
                return false;
            }
            if handled.get(key).is_some_and(|t| t.elapsed() < Duration::from_secs(300)) {
                return false;
            }
            handled.insert(key.clone(), Instant::now());
            ready.push(p.path.clone());
            false
        });
    }
    if !ready.is_empty() {
        ready.sort_by(|a, b| natural_path_cmp(a, b));
        engine.enqueue(ready, TaskSource::Watch, ArchiveMode::Extract);
    }
}
