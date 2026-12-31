//! 任务引擎：维护任务队列，逐个处理压缩文件。
//! 任务进行中可以继续拖入，新文件排到队尾；递归解压的文件排到队首。
//! 正在处理很大的压缩包时，排队中的小压缩包由另一个线程先处理（最多同时两个），前提是硬盘适合同时读写。

use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime};

use chrono::Local;

use crate::collector;
use crate::disk;
use crate::fileops::{self, path_key};
use crate::history::{HistoryRecord, HistoryStore};
use crate::models::{ArchiveItem, ArchiveMode, ArchiveResult, ResultKind, ResultState, FAKE_PASSWORD};
use crate::passwords::PasswordStore;
use crate::processor::{self, Processed};
use crate::settings::{AppSettings, SettingsStore};
use crate::sevenzip::{SevenZip, Sink};

const MAX_RECURSIVE_DEPTH: usize = 10;

/// 至少这么大的算大压缩包：同一批里排在最后；处理它的时候，更小的可以同时处理。
const LARGE_SIZE: u64 = 1 << 30;

/// 移到回收站最多等这么久。系统调用外壳插件时可能卡住，超时就跳过这一步，压缩包保留。
const RECYCLE_TIMEOUT: Duration = Duration::from_secs(15);

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum TaskSource {
    User,
    CommandLine,
    Watch,
    Recursive,
}

/// 一轮任务（从开始到全部完成，含递归解压）的统计。
#[derive(Clone, Debug, Default)]
pub struct RunSummary {
    pub success: usize,
    pub fail: usize,
    pub skip: usize,
    pub stopped: bool,
    pub elapsed: Duration,
    /// 停止时还没处理完的路径，用来“继续”。
    pub remaining: Vec<PathBuf>,
    pub by_result: BTreeMap<String, usize>,
}

impl RunSummary {
    pub fn total(&self) -> usize {
        self.success + self.fail + self.skip
    }
}

/// 引擎发出的事件，均在后台线程触发，界面需要自行切回界面线程。
#[derive(Clone, Debug)]
pub enum Event {
    RunStarted,
    /// 序号（从 1 开始），本批总数，文件。
    ItemStarted { index: usize, total: usize, file: PathBuf },
    Step(String),
    PasswordProgress { done: usize, total: usize },
    ExtractProgress(u32),
    ItemFinished(Box<ArchiveItem>, ArchiveMode),
    RunFinished(RunSummary),
    /// 提示信息，例如没有需要处理的文件。
    Notice(String),
    Error(String),
    /// 排队中的批次数。
    QueueChanged(usize),
}

struct Batch {
    id: u64,
    paths: Vec<PathBuf>,
    source: TaskSource,
    depth: usize,
    mode: ArchiveMode,
}

/// 哪个线程在处理。只有主线程报告进度，小文件线程只报告结果。
#[derive(Clone, Copy, PartialEq, Eq)]
enum Lane {
    Main = 0,
    Small = 1,
}

struct Current {
    path: PathBuf,
    size: u64,
    /// 已经解压完，只剩移到回收站等收尾。
    extracted: bool,
}

struct State {
    queue: VecDeque<Batch>,
    running: bool,
    stop_now: Arc<AtomicBool>,
    stop_after_current: bool,
    summary: RunSummary,
    run_start: Instant,
    /// 第几轮任务。强制结束卡住的一轮时加一，旧线程之后的进度和统计都不再生效。
    generation: u64,
    /// 两个线程各自正在处理的文件。
    current: [Option<Current>; 2],
    /// 小文件线程在运行。
    small_running: bool,
    next_batch: u64,
}

/// 一个文件试过、确定不对的密码。文件变了（大小、修改时间、分卷数不同）就不再算数。
struct Tried {
    stamp: (u64, Option<SystemTime>, usize),
    passwords: HashSet<String>,
}

fn stamp_of(item: &ArchiveItem) -> (u64, Option<SystemTime>, usize) {
    let meta = std::fs::metadata(&item.members[0]).ok();
    (meta.as_ref().map_or(0, |m| m.len()), meta.and_then(|m| m.modified().ok()), item.members.len())
}

struct Inner {
    settings: Arc<SettingsStore>,
    passwords: Arc<PasswordStore>,
    history: Arc<HistoryStore>,
    dll: PathBuf,
    seven_zip: Mutex<Option<Arc<SevenZip>>>,
    events: Box<dyn Fn(Event) + Send + Sync>,
    state: Mutex<State>,
    touched: Mutex<Vec<(String, Instant)>>,
    session_passwords: Mutex<Vec<String>>,
    temp_passwords: Mutex<Vec<String>>,
    tried: Mutex<HashMap<String, Tried>>,
    last_password_progress: AtomicU64,
    epoch: Instant,
    large_size: AtomicU64,
    /// 两个位置能不能同时处理。
    together: Mutex<Arc<dyn Fn(&Path, &Path) -> bool + Send + Sync>>,
}

/// 一轮任务的进度回调：这一轮被强制结束后不再向界面报告。
struct RunSink {
    engine: Engine,
    generation: u64,
    lane: Lane,
}

impl Sink for RunSink {
    fn step(&self, text: &str) {
        if self.lane == Lane::Main {
            self.engine.emit(self.generation, Event::Step(text.to_string()));
        }
    }

    /// 试密码很快时每秒会有上千次进度，全部送到界面会拖慢界面线程；最多每 50 毫秒报告一次，最后一个总会报告。
    fn password_progress(&self, done: usize, total: usize) {
        if self.lane != Lane::Main {
            return;
        }
        let inner = &self.engine.inner;
        let now = inner.epoch.elapsed().as_millis() as u64;
        if done < total && now.saturating_sub(inner.last_password_progress.load(Ordering::Relaxed)) < 50 {
            return;
        }
        inner.last_password_progress.store(now, Ordering::Relaxed);
        self.engine.emit(self.generation, Event::PasswordProgress { done, total });
    }

    fn extract_progress(&self, percent: u32) {
        if self.lane == Lane::Main {
            self.engine.emit(self.generation, Event::ExtractProgress(percent));
        }
    }

    /// 移动文件之前就记下，监视文件夹不会把正在放进去的文件当成新文件。
    fn output_dir(&self, dir: &Path) {
        self.engine.touch(dir);
    }
}

/// 任务引擎，可以克隆后在多处使用。
#[derive(Clone)]
pub struct Engine {
    inner: Arc<Inner>,
}

impl Engine {
    pub fn new(
        settings: Arc<SettingsStore>,
        passwords: Arc<PasswordStore>,
        history: Arc<HistoryStore>,
        dll: &Path,
        events: impl Fn(Event) + Send + Sync + 'static,
    ) -> Self {
        Self {
            inner: Arc::new(Inner {
                settings,
                passwords,
                history,
                dll: dll.to_path_buf(),
                seven_zip: Mutex::new(None),
                events: Box::new(events),
                state: Mutex::new(State {
                    queue: VecDeque::new(),
                    running: false,
                    stop_now: Arc::new(AtomicBool::new(false)),
                    stop_after_current: false,
                    summary: RunSummary::default(),
                    run_start: Instant::now(),
                    generation: 0,
                    current: [None, None],
                    small_running: false,
                    next_batch: 0,
                }),
                touched: Mutex::new(Vec::new()),
                session_passwords: Mutex::new(Vec::new()),
                temp_passwords: Mutex::new(Vec::new()),
                tried: Mutex::new(HashMap::new()),
                last_password_progress: AtomicU64::new(0),
                epoch: Instant::now(),
                large_size: AtomicU64::new(LARGE_SIZE),
                together: Mutex::new(Arc::new(|a, b| disk::can_run_together(&disk::disk_of(a), &disk::disk_of(b)))),
            }),
        }
    }

    /// 测试用：改变大压缩包的门槛，以及哪些位置可以同时处理。
    pub fn set_parallel_rule(&self, large_size: u64, together: impl Fn(&Path, &Path) -> bool + Send + Sync + 'static) {
        self.inner.large_size.store(large_size, Ordering::Relaxed);
        *self.inner.together.lock().unwrap() = Arc::new(together);
    }

    /// 首页输入的密码，优先级仅次于本次运行中成功过的密码。
    pub fn set_temp_passwords(&self, list: Vec<String>) {
        *self.inner.temp_passwords.lock().unwrap() = list;
    }

    /// 忘掉这个文件试过的密码，下次从头试。用户明确要求重新解压时调用。
    pub fn forget_tried(&self, path: &Path) {
        self.inner.tried.lock().unwrap().remove(&path_key(path));
    }

    pub fn is_busy(&self) -> bool {
        self.inner.state.lock().unwrap().running
    }

    pub fn queued_batches(&self) -> usize {
        self.inner.state.lock().unwrap().queue.len()
    }

    pub fn enqueue(&self, paths: Vec<PathBuf>, source: TaskSource, mode: ArchiveMode) {
        let paths: Vec<PathBuf> = paths.into_iter().filter(|p| !p.as_os_str().is_empty()).collect();
        if paths.is_empty() {
            return;
        }
        let queued = {
            let mut st = self.inner.state.lock().unwrap();
            let id = Self::new_batch_id(&mut st);
            st.queue.push_back(Batch { id, paths, source, depth: 0, mode });
            self.ensure_worker(&mut st);
            self.ensure_small_worker(&mut st);
            st.queue.len()
        };
        (self.inner.events)(Event::QueueChanged(queued));
    }

    /// 立即停止：中断当前的 7-Zip 调用，清空队列。正在解压的内容在临时文件夹里，会被删掉。
    /// 没处理的文件记在本轮统计的 remaining 里，可以继续。
    pub fn stop_now(&self) {
        {
            let mut st = self.inner.state.lock().unwrap();
            if !st.running {
                return;
            }
            Self::keep_queued(&mut st);
            st.stop_now.store(true, Ordering::SeqCst);
        }
        (self.inner.events)(Event::QueueChanged(0));
    }

    /// 当前文件处理完成后停止，其余同 stop_now。
    pub fn stop_after_current(&self) {
        {
            let mut st = self.inner.state.lock().unwrap();
            if !st.running {
                return;
            }
            Self::keep_queued(&mut st);
            st.stop_after_current = true;
        }
        (self.inner.events)(Event::QueueChanged(0));
    }

    /// 点了“立即停止”但当前这一步一直停不下来时（例如系统调用卡住），由界面调用：
    /// 直接结束这一轮，让界面恢复、可以开始新的任务。卡住的线程留在后台，它之后的进度和统计都被忽略，
    /// 只有处理完的文件结果还会报告。没在停止中时什么都不做，返回 false。
    /// run 是点停止时 current_run() 的值，只结束那一轮，不会误伤之后新开始的任务。
    pub fn abandon_stuck_run(&self, run: u64) -> bool {
        let finished = {
            let mut st = self.inner.state.lock().unwrap();
            if st.generation != run || !st.running || !st.stop_now.load(Ordering::SeqCst) {
                return false;
            }
            st.generation += 1;
            // 还没解压完的文件记进“剩下的”，可以继续；已经解压完、只剩收尾的不再重复解压
            for c in std::mem::take(&mut st.current).into_iter().flatten().filter(|c| !c.extracted) {
                st.summary.remaining.push(c.path);
            }
            st.small_running = false;
            st.summary.stopped = true;
            st.summary.elapsed = st.run_start.elapsed();
            st.running = false;
            std::mem::take(&mut st.summary)
        };
        (self.inner.events)(Event::RunFinished(finished));
        let mut st = self.inner.state.lock().unwrap();
        if !st.queue.is_empty() {
            self.ensure_worker(&mut st);
        }
        true
    }

    /// 当前这一轮任务的编号，配合 abandon_stuck_run 使用。
    pub fn current_run(&self) -> u64 {
        self.inner.state.lock().unwrap().generation
    }

    /// 发给界面。被强制结束的那一轮只报告处理完的文件结果，其余都丢掉。
    fn emit(&self, generation: u64, ev: Event) {
        if matches!(ev, Event::ItemFinished(..)) || self.is_current(generation) {
            (self.inner.events)(ev);
        }
    }

    fn is_current(&self, generation: u64) -> bool {
        self.inner.state.lock().unwrap().generation == generation
    }

    fn keep_queued(st: &mut State) {
        let paths: Vec<PathBuf> = st.queue.drain(..).flat_map(|b| b.paths).collect();
        st.summary.remaining.extend(paths);
    }

    /// 监视文件夹用：判断路径是否是本程序最近解压或移动产生的，避免重复处理。
    pub fn is_recently_touched(&self, path: &Path) -> bool {
        let mut touched = self.inner.touched.lock().unwrap();
        touched.retain(|(_, t)| t.elapsed() < Duration::from_secs(300));
        let key = path_key(path);
        let sep = std::path::MAIN_SEPARATOR;
        touched.iter().any(|(p, _)| key == *p || key.starts_with(&format!("{p}{sep}")))
    }

    fn touch(&self, path: &Path) {
        self.inner.touched.lock().unwrap().push((path_key(path), Instant::now()));
    }

    fn ensure_worker(&self, st: &mut State) {
        if st.running {
            return;
        }
        st.running = true;
        st.stop_now = Arc::new(AtomicBool::new(false));
        st.stop_after_current = false;
        st.summary = RunSummary::default();
        st.run_start = Instant::now();
        st.generation += 1;
        st.current = [None, None];
        st.small_running = false;
        let generation = st.generation;
        let me = self.clone();
        std::thread::Builder::new().name("engine".into()).spawn(move || me.run_loop(generation)).expect("无法创建后台线程");
    }

    fn run_loop(&self, generation: u64) {
        self.emit(generation, Event::RunStarted);
        loop {
            let (batch, queued) = {
                let mut st = self.inner.state.lock().unwrap();
                // 这一轮已被强制结束：新的一轮由别的线程负责
                if st.generation != generation {
                    return;
                }
                if st.stop_after_current || st.stop_now.load(Ordering::SeqCst) {
                    break;
                }
                match st.queue.pop_front() {
                    Some(b) => (b, st.queue.len()),
                    // 小文件线程可能还会解出要继续解压的压缩包
                    None if st.small_running => {
                        drop(st);
                        std::thread::sleep(Duration::from_millis(20));
                        continue;
                    }
                    None => break,
                }
            };
            self.emit(generation, Event::QueueChanged(queued));
            self.process_batch_safely(batch, generation, Lane::Main);
        }
        // 停止时小文件线程也在收尾，等它结束再报告
        while {
            let st = self.inner.state.lock().unwrap();
            st.generation == generation && st.small_running
        } {
            std::thread::sleep(Duration::from_millis(20));
        }
        let finished = {
            let mut st = self.inner.state.lock().unwrap();
            if st.generation != generation {
                return;
            }
            st.current = [None, None];
            st.summary.stopped = st.stop_now.load(Ordering::SeqCst) || st.stop_after_current;
            st.summary.elapsed = st.run_start.elapsed();
            st.running = false;
            std::mem::take(&mut st.summary)
        };
        (self.inner.events)(Event::RunFinished(finished));
        // 停止后用户又拖入了新文件：开始新的一轮
        let mut st = self.inner.state.lock().unwrap();
        if !st.queue.is_empty() {
            self.ensure_worker(&mut st);
        }
    }

    fn new_batch_id(st: &mut State) -> u64 {
        st.next_batch += 1;
        st.next_batch
    }

    fn process_batch_safely(&self, batch: Batch, generation: u64, lane: Lane) {
        let r = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| self.process_batch(batch, generation, lane)));
        if let Err(e) = r {
            let msg = e.downcast_ref::<&str>().map(|s| s.to_string()).or_else(|| e.downcast_ref::<String>().cloned()).unwrap_or_default();
            self.emit(generation, Event::Error(format!("处理出错：{msg}")));
        }
    }

    /// 主线程正在处理的大压缩包；不是大的、已经解压完或正在停止时为 None。
    fn large_in_progress(&self, st: &State) -> Option<PathBuf> {
        if !st.running || st.stop_after_current || st.stop_now.load(Ordering::SeqCst) {
            return None;
        }
        let large = self.inner.large_size.load(Ordering::Relaxed);
        st.current[Lane::Main as usize].as_ref().filter(|c| !c.extracted && c.size >= large).map(|c| c.path.clone())
    }

    /// 主线程在处理大压缩包、后面又有排队的，就开小文件线程。
    fn ensure_small_worker(&self, st: &mut State) {
        if st.small_running || st.queue.is_empty() || self.large_in_progress(st).is_none() {
            return;
        }
        let generation = st.generation;
        let me = self.clone();
        st.small_running = std::thread::Builder::new().name("engine-small".into()).spawn(move || me.run_small(generation)).is_ok();
    }

    /// 小文件线程：从队列里挑总大小不到大压缩包门槛的批次处理。没有合适的，或主线程的大压缩包处理完了，就退出。
    fn run_small(&self, generation: u64) {
        let together = self.inner.together.lock().unwrap().clone();
        let large_size = self.inner.large_size.load(Ordering::Relaxed);
        let mut unfit: HashSet<u64> = HashSet::new();
        loop {
            let (big, id, paths) = {
                let mut st = self.inner.state.lock().unwrap();
                if st.generation != generation {
                    return;
                }
                let next = st.queue.iter().find(|b| !unfit.contains(&b.id)).map(|b| (b.id, b.paths.clone()));
                match (self.large_in_progress(&st), next) {
                    (Some(big), Some((id, paths))) => (big, id, paths),
                    _ => {
                        st.small_running = false;
                        return;
                    }
                }
            };
            // 算大小、查硬盘都可能要一会儿，不占锁
            let size = fileops::total_size(&paths);
            if size >= large_size || !paths.iter().all(|p| together(&big, p)) {
                unfit.insert(id);
                continue;
            }
            let taken = {
                let mut st = self.inner.state.lock().unwrap();
                if st.generation != generation {
                    return;
                }
                let i = st.queue.iter().position(|b| b.id == id);
                i.and_then(|i| st.queue.remove(i)).map(|b| (b, st.queue.len()))
            };
            // 可能刚被主线程取走
            if let Some((batch, queued)) = taken {
                self.emit(generation, Event::QueueChanged(queued));
                self.process_batch_safely(batch, generation, Lane::Small);
            }
        }
    }

    fn seven_zip(&self) -> Option<Arc<SevenZip>> {
        let mut sz = self.inner.seven_zip.lock().unwrap();
        if sz.is_none() {
            *sz = SevenZip::load(&self.inner.dll).map(Arc::new);
        }
        sz.clone()
    }

    fn stopping(&self, generation: u64) -> bool {
        let st = self.inner.state.lock().unwrap();
        st.generation != generation || st.stop_now.load(Ordering::SeqCst) || st.stop_after_current
    }

    fn keep_remaining(&self, generation: u64, paths: impl IntoIterator<Item = PathBuf>) {
        let mut st = self.inner.state.lock().unwrap();
        if st.generation == generation {
            st.summary.remaining.extend(paths);
        }
    }

    /// 记下正在处理的文件。
    fn set_current(&self, generation: u64, lane: Lane, current: Option<Current>) {
        let mut st = self.inner.state.lock().unwrap();
        if st.generation == generation {
            st.current[lane as usize] = current;
            self.ensure_small_worker(&mut st);
        }
    }

    fn process_batch(&self, batch: Batch, generation: u64, lane: Lane) {
        let mut s = self.inner.settings.snapshot();
        let mode = batch.mode;
        let Some(sz) = self.seven_zip() else {
            self.emit(generation, Event::Notice("7-Zip 无法加载，请退出后重新打开 BetterUnzip".into()));
            return;
        };
        let stop = self.inner.state.lock().unwrap().stop_now.clone();
        let sink: Arc<dyn Sink> = Arc::new(RunSink { engine: self.clone(), generation, lane });
        sink.step("准备");
        let files = collector::expand_paths(&batch.paths);
        let archives: Vec<PathBuf> = files.into_iter().filter(|f| collector::is_archive(f)).collect();
        let mut items = collector::group(&archives);
        // 跳过规则也用于压缩包本身：文件夹里和监视到的同名压缩包（例如 营销.zip）不处理；直接拖入的文件照常处理
        let found = items.len();
        if s.filter_enabled {
            let explicit: Vec<String> = match batch.source {
                TaskSource::User | TaskSource::CommandLine => batch.paths.iter().map(|p| path_key(&fileops::full_path(p))).collect(),
                _ => Vec::new(),
            };
            let rules = crate::sevenzip::compile_rules(&s.filter_rules);
            items.retain(|item| {
                item.members.iter().any(|m| explicit.contains(&path_key(m))) || !crate::sevenzip::name_excluded(&rules, &item.file_path)
            });
        }
        if items.is_empty() {
            if matches!(batch.source, TaskSource::User | TaskSource::CommandLine) {
                let text = if found > 0 { "压缩包都符合跳过规则，没有处理" } else { "没有找到压缩包" };
                self.emit(generation, Event::Notice(text.into()));
            }
            return;
        }
        if mode == ArchiveMode::Test {
            s.extract_nested = false;
        }

        // 大的排到最后，小的先完成；大小相近的保持原来的顺序
        let large_size = self.inner.large_size.load(Ordering::Relaxed);
        items.sort_by_key(|item| fileops::total_size(&item.members) >= large_size);

        let mut for_recursion = Vec::new();
        let total = items.len();
        for (i, mut item) in items.into_iter().enumerate() {
            if self.stopping(generation) {
                // 这个和后面的都没处理
                self.keep_remaining(generation, std::iter::once(item.file_path.clone()));
                continue;
            }
            let size = fileops::total_size(&item.members);
            let current = |extracted| Some(Current { path: item.file_path.clone(), size, extracted });
            self.set_current(generation, lane, current(false));
            if lane == Lane::Main {
                self.emit(generation, Event::ItemStarted { index: i + 1, total, file: item.file_path.clone() });
            }
            let from_archive = batch.source == TaskSource::Recursive;
            let current_done = current(true);
            item.from_archive = from_archive;
            let p = self.find_and_extract(&sz, &item, &s, mode, &stop, &sink, generation);
            self.set_current(generation, lane, current_done);
            item.result = p.result;
            item.extract_path = p.main.clone();
            if let Some(m) = &p.main {
                self.touch(m);
            }
            // 解压时已经认出了哪些是压缩包，递归时只处理它们，不再把解出的每个文件都打开看一遍
            if item.result.is_success() && mode == ArchiveMode::Extract {
                for_recursion.extend(p.nested);
            }
            // 停止时被打断的这个文件也算没处理完
            if item.result.kind == ResultKind::UserStopped {
                self.keep_remaining(generation, std::iter::once(item.file_path.clone()));
            }
            Self::post_process(&mut item, mode, &stop, sink.as_ref());
            self.finish(item, mode, generation, lane);
        }

        if mode != ArchiveMode::Extract || !s.extract_nested || for_recursion.is_empty() || batch.depth >= MAX_RECURSIVE_DEPTH {
            return;
        }
        let mut st = self.inner.state.lock().unwrap();
        if st.generation != generation {
            return;
        }
        if st.stop_now.load(Ordering::SeqCst) || st.stop_after_current {
            st.summary.remaining.extend(for_recursion);
        } else {
            let id = Self::new_batch_id(&mut st);
            st.queue.push_front(Batch {
                id,
                paths: for_recursion,
                source: TaskSource::Recursive,
                depth: batch.depth + 1,
                mode: ArchiveMode::Extract,
            });
        }
    }

    /// 处理一个文件，记住试过的密码。处理途中用户加了新密码，失败后马上用新的再试。
    #[allow(clippy::too_many_arguments)]
    fn find_and_extract(&self, sz: &SevenZip, item: &ArchiveItem, s: &AppSettings, mode: ArchiveMode, stop: &Arc<AtomicBool>, sink: &Arc<dyn Sink>, generation: u64) -> Processed {
        let (key, stamp) = (path_key(&item.file_path), stamp_of(item));
        // 只试还没试过的密码：密码不对是确定的结果，同一个文件不用再试一遍
        let untried = || {
            let mut list = self.build_candidates();
            if let Some(t) = self.inner.tried.lock().unwrap().get(&key).filter(|t| t.stamp == stamp) {
                list.retain(|c| !t.passwords.contains(c));
            }
            list
        };
        let mut candidates = untried();
        loop {
            let p = processor::process(sz, item, &candidates, s, mode, stop, sink);
            {
                let mut tried = self.inner.tried.lock().unwrap();
                if p.result.kind != ResultKind::WrongPassword {
                    tried.remove(&key);
                    return p;
                }
                let t = tried.entry(key.clone()).or_insert_with(|| Tried { stamp, passwords: HashSet::new() });
                if t.stamp != stamp {
                    *t = Tried { stamp, passwords: HashSet::new() };
                }
                t.passwords.extend(candidates);
            }
            candidates = untried();
            if candidates.is_empty() || self.stopping(generation) {
                return p;
            }
        }
    }

    /// 候选密码顺序：本次运行中成功过的 → 首页输入的 → 密码本（使用次数多的在前）。
    fn build_candidates(&self) -> Vec<String> {
        let mut result = Vec::new();
        let mut seen = std::collections::HashSet::new();
        seen.insert(FAKE_PASSWORD.to_string());
        seen.insert(String::new());
        let session = self.inner.session_passwords.lock().unwrap().clone();
        let temp = self.inner.temp_passwords.lock().unwrap().clone();
        for pw in session.into_iter().chain(temp).chain(self.inner.passwords.ordered()) {
            if seen.insert(pw.clone()) {
                result.push(pw);
            }
        }
        result
    }

    /// 解压成功后把压缩包移到回收站；失败时不动。
    /// 网络位置和 U 盘没有回收站，系统会直接永久删除，这时保留压缩包并说明。
    /// 系统处理卡住（例如改成 .pdf 的压缩包让 PDF 插件卡住）时最多等 RECYCLE_TIMEOUT，点停止也不再等。
    fn post_process(item: &mut ArchiveItem, mode: ArchiveMode, stop: &AtomicBool, sink: &dyn Sink) {
        if mode != ArchiveMode::Extract || !item.result.is_success() {
            return;
        }
        if !fileops::has_recycle_bin(&item.file_path) {
            item.notes.push("这个位置没有回收站，压缩包已保留".into());
            return;
        }
        sink.step("移到回收站");
        match fileops::delete_to_recycle_bin_with_timeout(&item.members, RECYCLE_TIMEOUT, stop) {
            Ok(()) => item.source_recycled = true,
            Err(e) if e.kind() == std::io::ErrorKind::TimedOut => {
                item.notes.push(format!("移到回收站超过 {} 秒没完成，已跳过，压缩包可能还在原处", RECYCLE_TIMEOUT.as_secs()))
            }
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => item.notes.push("停止时还没移到回收站，压缩包可能还在原处".into()),
            Err(e) => item.notes.push(format!("压缩包没能移到回收站：{e}")),
        }
    }

    fn finish(&self, mut item: ArchiveItem, mode: ArchiveMode, generation: u64, lane: Lane) {
        item.finished_at = Some(Local::now());
        let r = item.result.clone();
        {
            let mut st = self.inner.state.lock().unwrap();
            if st.generation == generation {
                st.current[lane as usize] = None;
            }
        }
        // 停止时被打断的文件不算失败，它记在“剩下的”里，可以继续；被强制结束的那一轮不再计入统计
        if r.kind != ResultKind::UserStopped && self.is_current(generation) {
            let mut st = self.inner.state.lock().unwrap();
            match r.state() {
                ResultState::Success => st.summary.success += 1,
                ResultState::Fail => st.summary.fail += 1,
                ResultState::Skip => st.summary.skip += 1,
            }
            let key = if r.kind == ResultKind::Skip { "跳过".to_string() } else { r.text() };
            *st.summary.by_result.entry(key).or_default() += 1;
        }
        if r.is_success() {
            if let Some(pw) = r.password.as_ref().filter(|p| *p != FAKE_PASSWORD) {
                {
                    let mut session = self.inner.session_passwords.lock().unwrap();
                    session.retain(|p| p != pw);
                    session.insert(0, pw.clone());
                }
                // 用上的密码都存进密码本，包括首页临时输入的密码
                self.inner.passwords.increase_use_count(std::slice::from_ref(pw));
            }
        }
        if r.kind != ResultKind::UserStopped {
            self.inner.history.add(HistoryRecord::from_item(&item, mode));
        }
        (self.inner.events)(Event::ItemFinished(Box::new(item), mode));
    }
}

/// 结果显示用：失败的文件是否可以输入密码重试。
pub fn needs_password(r: &ArchiveResult) -> bool {
    r.kind == ResultKind::WrongPassword
}
