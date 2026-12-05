//! 监视文件夹：有新文件出现时，等文件大小稳定、且没有被其他程序占用（即下载或复制完成）后，再交给任务引擎。
//! 本程序自己解压、移动产生的文件会被忽略，避免重复处理。

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use notify::{Event, EventKind, RecursiveMode, Watcher};

use crate::engine::{Engine, TaskSource};
use crate::fileops::path_key;
use crate::models::{ArchiveMode, TEMP_FOLDER_PREFIX};

struct Pending {
    path: PathBuf,
    size: Option<u64>,
    stable: u32,
}

struct Shared {
    pending: Mutex<HashMap<String, Pending>>,
    handled: Mutex<HashMap<String, Instant>>,
}

/// 监视若干文件夹（含各级子文件夹）。丢弃时停止监视。
pub struct FolderWatcher {
    _watchers: Vec<notify::RecommendedWatcher>,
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
        let shared = Arc::new(Shared { pending: Mutex::new(HashMap::new()), handled: Mutex::new(HashMap::new()) });
        let on_error = Arc::new(on_error);
        let mut watchers = Vec::new();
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
                        if ignored(&p) || !p.is_file() {
                            continue;
                        }
                        let mut pending = sh.pending.lock().unwrap();
                        let e = pending.entry(path_key(&p)).or_insert(Pending { path: p.clone(), size: None, stable: 0 });
                        e.stable = 0;
                    }
                }
                Err(e) => err(format!("监视文件夹出错：{name}，{e}")),
            };
            match notify::recommended_watcher(handler) {
                Ok(mut w) => match w.watch(folder, RecursiveMode::Recursive) {
                    Ok(()) => watchers.push(w),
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
        std::thread::Builder::new()
            .name("watcher".into())
            .spawn(move || {
                while a.load(Ordering::SeqCst) {
                    std::thread::sleep(interval);
                    if !a.load(Ordering::SeqCst) {
                        break;
                    }
                    check(&shared, &engine, stable_checks);
                }
            })
            .ok()?;
        Some(FolderWatcher { _watchers: watchers, alive })
    }
}

/// 检查等待中的文件，写入完成的交给任务引擎。
fn check(shared: &Shared, engine: &Engine, stable_checks: u32) {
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
        engine.enqueue(ready, TaskSource::Watch, ArchiveMode::Extract);
    }
}
