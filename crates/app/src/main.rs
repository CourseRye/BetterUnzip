#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod bundled;
mod platform;
mod tray;

use std::cell::{Cell, RefCell};
use std::fs::OpenOptions;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::sync::Arc;
use std::time::Duration;

use bu_core::engine::{Engine, Event, RunSummary, TaskSource};
use bu_core::fileops::AppPaths;
use bu_core::history::{HistoryRecord, HistoryStore, RECENT_COUNT};
use bu_core::layout::LayoutMode;
use bu_core::models::{ArchiveItem, ArchiveMode, ResultKind, ResultState, APP_NAME};
use bu_core::passwords::{self, Imported, PasswordEntry, PasswordStore};
use bu_core::settings::SettingsStore;
use bu_core::single_instance::{normalize_args, SingleInstance};
use bu_core::watcher::FolderWatcher;
use chrono::{DateTime, Local};
use slint::winit_030::{winit, EventResult, WinitWindowAccessor};
use slint::{ComponentHandle, Model, ModelRc, SharedString, VecModel};

slint::include_modules!();

/// 界面线程上的全部状态。
struct App {
    ui: MainWindow,
    paths: AppPaths,
    settings: Arc<SettingsStore>,
    passwords: Arc<PasswordStore>,
    engine: Engine,
    watcher: RefCell<Option<FolderWatcher>>,
    temp_passwords: Rc<VecModel<SharedString>>,
    results: Rc<VecModel<ResultRow>>,
    watch_folders: Rc<VecModel<SharedString>>,
    password_rows: Rc<VecModel<PasswordRow>>,
    password_filter: RefCell<String>,
    deleted: RefCell<Vec<PasswordEntry>>,
    remaining: RefCell<Vec<PathBuf>>,
    progress: RefCell<(usize, usize)>,
    dropped: RefCell<Vec<PathBuf>>,
    /// 每次加入新密码时加一，以及正在处理的文件开始时的值：处理途中加了密码，失败后要再试一次。
    password_version: Cell<u64>,
    item_password_version: Cell<u64>,
}

thread_local! {
    static APP: RefCell<Option<Rc<App>>> = const { RefCell::new(None) };
}

/// 点停止后最多等这么久，还没停下来就强制结束这一轮。
const STOP_GRACE: Duration = Duration::from_secs(5);

/// 监视的文件这么久检查一次，连续几次没有变化、也没被占用就算写完了，合起来约 1 秒。
const WATCH_INTERVAL: Duration = Duration::from_millis(300);
const WATCH_STABLE_CHECKS: u32 = 3;

fn with_app(f: impl FnOnce(&Rc<App>)) {
    APP.with(|a| {
        if let Some(app) = a.borrow().as_ref() {
            f(app)
        }
    });
}

fn log(paths: &AppPaths, message: &str) {
    if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(paths.log_file()) {
        let _ = writeln!(f, "[{}] {message}\n", Local::now().format("%Y-%m-%d %H:%M:%S"));
    }
}

fn file_name(p: &Path) -> String {
    p.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_else(|| p.display().to_string())
}

fn time_text(t: &DateTime<Local>) -> String {
    if t.date_naive() == Local::now().date_naive() { t.format("%H:%M").to_string() } else { t.format("%-m月%-d日").to_string() }
}

/// 首页结果列表中的一行：刚处理完的和历史记录用同一种说法。
#[allow(clippy::too_many_arguments)]
fn make_row(file: &Path, state: ResultState, needs_password: bool, result_text: &str, password: &str, extract: Option<&Path>, detail: &str, time: &DateTime<Local>) -> ResultRow {
    let mut parts = vec![time_text(time), result_text.to_string()];
    if !password.is_empty() {
        parts.push(format!("密码 {password}"));
    }
    if !detail.is_empty() {
        parts.push(detail.to_string());
    }
    let needs_password = needs_password && file.is_file();
    ResultRow {
        title: file_name(file).into(),
        // 用全角空格分隔，不用符号
        subtitle: parts.join("\u{3000}").into(),
        state: match state {
            ResultState::Success => 0,
            ResultState::Skip => 1,
            _ if needs_password => 2,
            _ => 3,
        },
        can_open: state == ResultState::Success && extract.is_some(),
        needs_password,
        file_path: file.display().to_string().into(),
        extract_path: extract.map(|p| p.display().to_string()).unwrap_or_default().into(),
        password: password.into(),
    }
}

fn row_from_item(item: &ArchiveItem, mode: ArchiveMode) -> ResultRow {
    let text = if item.result.is_success() {
        if mode == ArchiveMode::Extract { "已解压".to_string() } else { "已找到密码".to_string() }
    } else {
        item.result.text()
    };
    make_row(
        &item.file_path,
        item.result.state(),
        item.result.kind == ResultKind::WrongPassword,
        &text,
        &item.result.password_text(),
        item.extract_path.as_deref(),
        &item.detail_text(),
        &item.finished_at.unwrap_or_else(Local::now),
    )
}

fn row_from_record(r: &HistoryRecord) -> ResultRow {
    let text = if r.state != ResultState::Success {
        r.result_text.clone()
    } else if r.mode == ArchiveMode::Extract {
        "已解压".into()
    } else {
        "已找到密码".into()
    };
    make_row(&r.file_path, r.state, r.needs_password, &text, &r.password, r.extract_path.as_deref(), &r.detail, &r.time)
}

impl App {
    fn enqueue(&self, paths: Vec<PathBuf>, source: TaskSource) {
        self.engine.enqueue(paths, source, ArchiveMode::Extract);
    }

    /// 选择文件的对话框归主窗口所有：主窗口置顶时，对话框仍显示在它前面。
    fn dialog(&self) -> rfd::FileDialog {
        self.ui.window().with_winit_window(|w| rfd::FileDialog::new().set_parent(w)).unwrap_or_default()
    }

    fn show_error(&self, message: &str) {
        self.ui.set_global_error(true);
        self.ui.set_global_message(message.into());
    }

    fn update_overall(&self) {
        let (index, total) = *self.progress.borrow();
        if total == 0 {
            return;
        }
        let queued = self.engine.queued_batches();
        let extra = if queued > 0 { format!("，还有 {queued} 批排队") } else { String::new() };
        self.ui.set_overall_text(format!("{index} / {total}{extra}").into());
    }

    fn handle(&self, ev: Event) {
        let ui = &self.ui;
        match ev {
            Event::RunStarted => {
                *self.progress.borrow_mut() = (0, 0);
                ui.set_busy(true);
                ui.set_stopping(false);
                ui.set_summary_message("".into());
                ui.set_summary_resume(false);
                ui.set_current_file("准备中".into());
                ui.set_stage_text("".into());
                ui.set_stage_progress(0.0);
                ui.set_overall_text("".into());
            }
            Event::ItemStarted { index, total, file } => {
                *self.progress.borrow_mut() = (index, total);
                self.item_password_version.set(self.password_version.get());
                ui.set_current_file(file_name(&file).into());
                ui.set_stage_text("检查压缩包".into());
                ui.set_stage_progress(0.0);
                self.update_overall();
            }
            Event::Step(s) => ui.set_stage_text(s.into()),
            Event::PasswordProgress { done, total } => {
                ui.set_stage_text(format!("找密码 {done} / {total}").into());
                ui.set_stage_progress(if total == 0 { 0.0 } else { done as f32 / total as f32 });
            }
            Event::ExtractProgress(p) => {
                ui.set_stage_text(format!("解压 {p}%").into());
                ui.set_stage_progress(p as f32 / 100.0);
            }
            Event::ItemFinished(item, mode) => {
                let added = self.password_version.get() != self.item_password_version.get();
                if added && item.result.kind == ResultKind::WrongPassword && !self.ui.get_stopping() {
                    self.enqueue(vec![item.file_path.clone()], TaskSource::User);
                    return;
                }
                self.results.insert(0, row_from_item(&item, mode));
                while self.results.row_count() > RECENT_COUNT {
                    self.results.remove(self.results.row_count() - 1);
                }
                self.refresh_password_count();
            }
            Event::RunFinished(summary) => self.on_run_finished(summary),
            Event::Notice(msg) => {
                ui.set_summary_resume(false);
                ui.set_summary_message(msg.into());
            }
            Event::Error(msg) => {
                log(&self.paths, &msg);
                self.show_error("处理出错，已记入日志");
            }
            Event::QueueChanged(_) => self.update_overall(),
        }
    }

    fn on_run_finished(&self, summary: RunSummary) {
        self.ui.set_busy(false);
        self.ui.set_stopping(false);
        // 每个文件的结果都在下面的列表里，不再重复汇总；只有停下来时提示可以接着做
        if summary.remaining.is_empty() {
            return;
        }
        let mut seen = std::collections::HashSet::new();
        let remaining: Vec<PathBuf> = summary.remaining.into_iter().filter(|p| seen.insert(bu_core::fileops::path_key(p))).collect();
        *self.remaining.borrow_mut() = remaining;
        self.ui.set_summary_message("已停止".into());
        self.ui.set_summary_resume(true);
    }

    fn sync_temp_passwords(&self) {
        self.engine.set_temp_passwords(self.temp_passwords.iter().map(|s| s.to_string()).collect());
    }

    /// 首页输入的密码：本次优先试，同时直接存进密码本。
    fn add_temp_passwords(&self, text: &str) {
        let list = passwords::parse_input(text);
        for pw in &list {
            if !self.temp_passwords.iter().any(|p| p == pw.as_str()) {
                self.temp_passwords.insert(0, pw.into());
            }
        }
        self.sync_temp_passwords();
        if !list.is_empty() {
            self.passwords.add(&list);
            self.password_version.set(self.password_version.get() + 1);
            self.refresh_password_count();
        }
    }

    /// 加了新密码后，重试列表里所有因为密码失败的文件（同一来源的压缩包往往是同一个密码），first 排在最前。
    /// 引擎只试还没试过的密码，所以重试很快。
    fn retry_failed(&self, first: Option<&str>) {
        let mut retry: Vec<PathBuf> = first.map(PathBuf::from).into_iter().collect();
        let mut i = 0;
        while i < self.results.row_count() {
            let r = self.results.row_data(i).unwrap();
            if r.needs_password && Path::new(r.file_path.as_str()).is_file() {
                if first != Some(r.file_path.as_str()) {
                    retry.push(PathBuf::from(r.file_path.as_str()));
                }
                self.results.remove(i);
            } else {
                i += 1;
            }
        }
        if !retry.is_empty() {
            self.ui.set_summary_message("".into());
            self.enqueue(retry, TaskSource::User);
        }
    }

    /// 密码本里加了 added 个新密码。
    fn on_passwords_added(&self, added: usize) {
        if added > 0 {
            self.password_version.set(self.password_version.get() + 1);
            self.retry_failed(None);
        }
    }

    fn refresh_password_count(&self) {
        self.ui.set_password_count(format!("{} 个", self.passwords.count()).into());
    }

    fn save_window_size(&self) {
        let size = self.ui.window().size().to_logical(self.ui.window().scale_factor());
        self.settings.update(|s| {
            s.window_width = size.width.round() as u32;
            s.window_height = size.height.round() as u32;
        });
    }

    fn load_settings_into_ui(&self) {
        let s = self.settings.snapshot();
        self.ui.set_pinned(s.pinned);
        self.ui.set_layout_index(if s.layout == LayoutMode::Flatten { 1 } else { 0 });
        self.ui.set_extract_nested(s.extract_nested);
        self.ui.set_filter_enabled(s.filter_enabled);
        self.ui.set_filter_rules(s.filter_rules.join("\n").into());
        self.ui.set_watch_enabled(s.watch_enabled && !s.watch_folders.is_empty());
        self.watch_folders.set_vec(s.watch_folders.iter().map(|f| SharedString::from(f.as_str())).collect::<Vec<_>>());
    }

    fn apply_watcher(&self) {
        let s = self.settings.snapshot();
        // 先停掉旧的，还没处理完的交给新的
        let unfinished = self.watcher.borrow_mut().take().map(|w| w.take_unfinished()).unwrap_or_default();
        if !s.watch_enabled {
            return;
        }
        let folders: Vec<PathBuf> = s.watch_folders.iter().map(PathBuf::from).collect();
        let paths = self.paths.clone();
        let w = FolderWatcher::start(&folders, self.engine.clone(), WATCH_INTERVAL, WATCH_STABLE_CHECKS, move |msg| log(&paths, &msg));
        if let Some(w) = &w {
            w.scan(&unfinished);
        }
        *self.watcher.borrow_mut() = w;
    }

    /// 选择并添加监视的文件夹，返回选中的；取消时为空。
    fn pick_watch_folders(&self) -> Vec<PathBuf> {
        let picked = self.dialog().set_title("选择要监视的文件夹（可多选）").pick_folders().unwrap_or_default();
        self.settings.update(|s| {
            for f in &picked {
                let f = f.display().to_string();
                if !s.watch_folders.iter().any(|x| x.eq_ignore_ascii_case(&f)) {
                    s.watch_folders.push(f);
                }
            }
        });
        picked
    }

    /// 刚添加的文件夹里原来就有的压缩包也解压。
    fn scan_watch_folders(&self, folders: &[PathBuf]) {
        if let Some(w) = self.watcher.borrow().as_ref() {
            w.scan(folders);
        }
    }

    // ---------- 密码本 ----------

    fn reload_passwords(&self) {
        let keyword = self.password_filter.borrow().trim().to_lowercase();
        let entries = self.passwords.entries();
        let total = entries.len();
        let shown: Vec<PasswordRow> = entries
            .into_iter()
            .filter(|e| keyword.is_empty() || e.password.to_lowercase().contains(&keyword))
            .map(|e| PasswordRow { password: e.password.into(), selected: false })
            .collect();
        let text = if keyword.is_empty() {
            format!("{total} 个")
        } else if shown.is_empty() {
            "没有找到，回车添加".to_string()
        } else {
            format!("{} / {total}", shown.len())
        };
        self.password_rows.set_vec(shown);
        self.ui.set_password_count_text(text.into());
        self.ui.set_password_selected_count(0);
        self.refresh_password_count();
    }

    fn password_info(&self, message: &str, error: bool, undo: bool) {
        self.ui.set_password_info_error(error);
        self.ui.set_password_info_undo(undo);
        self.ui.set_password_info(message.into());
    }

    fn import_passwords(&self) {
        let Some(files) = self.dialog()
            .set_title("导入密码")
            .add_filter("密码文件", &["txt", "ini", "json"])
            .add_filter("所有文件", &["*"])
            .pick_files()
        else {
            return;
        };
        let before = self.passwords.count();
        let mut failed = Vec::new();
        for f in &files {
            match passwords::read_password_file(f) {
                Ok(Imported::Entries(list)) => self.passwords.import(&list),
                Ok(Imported::Passwords(list)) => {
                    self.passwords.add(&list);
                }
                Err(e) => {
                    log(&self.paths, &format!("导入密码失败：{}，{e}", f.display()));
                    failed.push(file_name(f));
                }
            }
        }
        let added = self.passwords.count().saturating_sub(before);
        self.on_passwords_added(added);
        self.reload_passwords();
        let message = if added > 0 { format!("已导入 {added} 个") } else { "没有新密码".to_string() };
        if failed.is_empty() {
            self.password_info(&message, false, false);
        } else {
            let prefix = if added > 0 { format!("{message}，") } else { String::new() };
            self.password_info(&format!("{prefix}无法读取 {}", failed.join("、")), true, false);
        }
    }

    fn export_passwords(&self) {
        let Some(path) = self.dialog().set_title("导出密码").set_file_name("BetterUnzip 密码本.txt").add_filter("文本文件", &["txt"]).save_file() else {
            return;
        };
        match std::fs::write(&path, self.passwords.export_text()) {
            Ok(()) => self.password_info("已导出", false, false),
            Err(e) => {
                log(&self.paths, &format!("导出密码失败：{e}"));
                self.password_info("无法写入，换个位置试试", true, false);
            }
        }
    }

    /// 不弹确认框：直接删除，并提供撤销。
    fn delete_selected_passwords(&self) {
        let selected: Vec<String> = self.password_rows.iter().filter(|r| r.selected).map(|r| r.password.to_string()).collect();
        if selected.is_empty() {
            return;
        }
        let entries: Vec<PasswordEntry> = self.passwords.entries().into_iter().filter(|e| selected.contains(&e.password)).collect();
        self.passwords.delete(&selected);
        *self.deleted.borrow_mut() = entries;
        self.reload_passwords();
        self.password_info(&format!("已删除 {} 个", selected.len()), false, true);
    }
}

fn wire(app: &Rc<App>) {
    let ui = &app.ui;
    let a = app.clone();
    ui.on_pick_files(move || {
        if let Some(files) = a.dialog().set_title("选择要解压的文件").pick_files() {
            a.enqueue(files, TaskSource::User);
        }
    });
    let a = app.clone();
    ui.on_stop(move || {
        let run = a.engine.current_run();
        a.engine.stop_now();
        // 当前这一步可能卡在系统调用里停不下来：等一会儿还没停，就直接结束这一轮，界面不再一直显示“停止中”
        slint::Timer::single_shot(STOP_GRACE, move || {
            with_app(|a| {
                a.engine.abandon_stuck_run(run);
            })
        });
    });
    let a = app.clone();
    ui.on_add_temp_password(move |t| {
        if !passwords::parse_input(&t).is_empty() {
            a.add_temp_passwords(&t);
            a.retry_failed(None);
        }
    });
    let a = app.clone();
    ui.on_remove_temp_password(move |t| {
        if let Some(i) = a.temp_passwords.iter().position(|p| p == t) {
            a.temp_passwords.remove(i);
        }
        a.sync_temp_passwords();
    });
    let a = app.clone();
    ui.on_resume(move || {
        let remaining = std::mem::take(&mut *a.remaining.borrow_mut());
        a.ui.set_summary_message("".into());
        a.ui.set_summary_resume(false);
        a.enqueue(remaining, TaskSource::User);
    });
    ui.on_open_result(|row| {
        if !row.extract_path.is_empty() && Path::new(row.extract_path.as_str()).is_dir() {
            platform::open_folder(Path::new(row.extract_path.as_str()));
        } else {
            platform::show_in_explorer(Path::new(row.file_path.as_str()));
        }
    });
    // 在没找到密码的那一行输入密码：这个密码加入“先试的密码”，
    // 本轮所有需要密码的文件一起重试（同一来源的压缩包往往是同一个密码），这一行先试。
    let a = app.clone();
    ui.on_retry_with_password(move |row, text| {
        a.add_temp_passwords(&text);
        a.retry_failed(Some(row.file_path.as_str()));
    });
    let a = app.clone();
    ui.on_reextract(move |row| {
        let p = PathBuf::from(row.file_path.as_str());
        if p.is_file() {
            a.engine.forget_tried(&p);
            a.enqueue(vec![p], TaskSource::User);
        } else {
            a.ui.set_summary_resume(false);
            a.ui.set_summary_message("压缩包已经不在原来的位置".into());
        }
    });
    ui.on_open_extract_location(|row| platform::open_folder(Path::new(row.extract_path.as_str())));
    ui.on_open_source_location(|row| platform::show_in_explorer(Path::new(row.file_path.as_str())));
    ui.on_copy_text(|t| platform::copy_text(&t));

    let a = app.clone();
    ui.on_pin_toggled(move |on| {
        a.settings.update(|s| s.pinned = on);
        a.ui.set_pinned(on);
    });

    // 设置：每项修改立即保存
    let a = app.clone();
    ui.on_layout_changed(move |i| {
        a.settings.update(|s| s.layout = if i == 1 { LayoutMode::Flatten } else { LayoutMode::Tidy });
        a.ui.set_layout_index(i);
    });
    let a = app.clone();
    ui.on_extract_nested_changed(move |v| {
        a.settings.update(|s| s.extract_nested = v);
        a.ui.set_extract_nested(v);
    });
    let a = app.clone();
    ui.on_filter_enabled_changed(move |v| {
        a.settings.update(|s| s.filter_enabled = v);
        a.ui.set_filter_enabled(v);
    });
    let a = app.clone();
    ui.on_filter_rules_changed(move |t| {
        let rules: Vec<String> = t.replace('\r', "").split('\n').map(|l| l.trim().to_string()).filter(|l| !l.is_empty()).collect();
        a.settings.update(|s| s.filter_rules = rules);
    });
    // 打开开关时还没有文件夹，直接弹出选择框；取消就把开关关回去
    let a = app.clone();
    ui.on_watch_toggled(move |on| {
        let mut added = Vec::new();
        if on && a.settings.snapshot().watch_folders.is_empty() {
            added = a.pick_watch_folders();
            if added.is_empty() {
                a.ui.set_watch_enabled(false);
                return;
            }
        }
        a.settings.update(|s| s.watch_enabled = on);
        a.load_settings_into_ui();
        a.apply_watcher();
        a.scan_watch_folders(&added);
    });
    let a = app.clone();
    ui.on_add_watch_folder(move || {
        let added = a.pick_watch_folders();
        if !added.is_empty() {
            a.load_settings_into_ui();
            a.apply_watcher();
            a.scan_watch_folders(&added);
        }
    });
    let a = app.clone();
    ui.on_remove_watch_folder(move |f| {
        a.settings.update(|s| {
            s.watch_folders.retain(|x| x != f.as_str());
            // 最后一个文件夹也移除了，开关随之关闭
            if s.watch_folders.is_empty() {
                s.watch_enabled = false;
            }
        });
        a.load_settings_into_ui();
        a.apply_watcher();
    });
    let a = app.clone();
    ui.on_open_data_folder(move || platform::open_folder(&a.paths.data_dir));
    ui.on_open_url(|u| platform::open_url(&u));

    // 密码本
    let a = app.clone();
    ui.on_password_page_opened(move || a.reload_passwords());
    let a = app.clone();
    ui.on_password_search_changed(move |t| {
        *a.password_filter.borrow_mut() = t.to_string();
        a.reload_passwords();
    });
    let a = app.clone();
    ui.on_password_submit(move |t| {
        let list = passwords::parse_input(&t);
        if list.is_empty() {
            return;
        }
        let added = a.passwords.add(&list);
        a.on_passwords_added(added);
        *a.password_filter.borrow_mut() = String::new();
        a.reload_passwords();
        a.password_info(&if added > 0 { format!("已添加 {added} 个") } else { "已经有了".to_string() }, false, false);
    });
    let a = app.clone();
    ui.on_password_import(move || a.import_passwords());
    let a = app.clone();
    ui.on_password_export(move || a.export_passwords());
    let a = app.clone();
    ui.on_password_toggle(move |i| {
        let i = i as usize;
        if let Some(mut r) = a.password_rows.row_data(i) {
            r.selected = !r.selected;
            a.password_rows.set_row_data(i, r);
        }
        let count = a.password_rows.iter().filter(|r| r.selected).count();
        a.ui.set_password_selected_count(count as i32);
    });
    let a = app.clone();
    ui.on_password_delete_selected(move || a.delete_selected_passwords());
    let a = app.clone();
    ui.on_password_undo(move || {
        let entries = std::mem::take(&mut *a.deleted.borrow_mut());
        a.passwords.import(&entries);
        a.reload_passwords();
        a.ui.set_password_info("".into());
        a.ui.set_password_info_undo(false);
    });
}

/// 拖到窗口任意位置都交给任务引擎，任务进行中也可以继续拖入。
/// winit 每个文件发一次事件，攒一下再一起交给任务引擎。
fn wire_drop(ui: &MainWindow) {
    ui.window().on_winit_window_event(|_, ev| {
        match ev {
            winit::event::WindowEvent::HoveredFile(_) => with_app(|a| a.ui.set_dragging(true)),
            winit::event::WindowEvent::HoveredFileCancelled => with_app(|a| a.ui.set_dragging(false)),
            winit::event::WindowEvent::DroppedFile(p) => {
                let p = p.clone();
                with_app(|a| {
                    a.ui.set_dragging(false);
                    let first = a.dropped.borrow().is_empty();
                    a.dropped.borrow_mut().push(p);
                    if first {
                        slint::Timer::single_shot(Duration::from_millis(30), || {
                            with_app(|a| {
                                let list = std::mem::take(&mut *a.dropped.borrow_mut());
                                a.enqueue(list, TaskSource::User);
                            })
                        });
                    }
                });
            }
            _ => {}
        }
        EventResult::Propagate
    });
}

fn bring_to_front(ui: &MainWindow) {
    // 窗口可能隐藏在托盘里，先显示出来
    let _ = ui.show();
    ui.window().with_winit_window(|w| {
        w.set_minimized(false);
        w.focus_window();
    });
}

fn main() {
    let paths = AppPaths::create_default();
    let cwd = std::env::current_dir().unwrap_or_default();
    let args: Vec<String> = std::env::args().skip(1).collect();
    let startup = normalize_args(&args, &cwd);

    // 已有实例在运行时，把拖到 exe 上的文件转给它，然后直接退出
    let Some(instance) = SingleInstance::try_start(APP_NAME, &startup, |list| {
        let _ = slint::invoke_from_event_loop(move || {
            with_app(|a| {
                bring_to_front(&a.ui);
                if !list.is_empty() {
                    a.enqueue(list, TaskSource::CommandLine);
                }
            })
        });
    }) else {
        return;
    };

    let settings = Arc::new(SettingsStore::new(&paths.settings_file()));
    let passwords_store = Arc::new(PasswordStore::new(&paths.password_file(), &paths.backup_dir()));
    let history = Arc::new(HistoryStore::new(&paths.history_file()));
    // 算过的 7z 密钥存在 data 文件夹，下次直接用
    bu_core::keys::KEY_CACHE.use_file(&paths.key_cache_file());
    let unpacked = bundled::unpack(&paths);
    let dll = unpacked.as_ref().cloned().unwrap_or_default();
    let engine = Engine::new(settings.clone(), passwords_store.clone(), history.clone(), &dll, |ev| {
        let _ = slint::invoke_from_event_loop(move || with_app(|a| a.handle(ev)));
    });

    let ui = MainWindow::new().expect("无法创建窗口");
    let s = settings.snapshot();
    ui.window().set_size(slint::LogicalSize::new(s.window_width.max(420) as f32, s.window_height.max(480) as f32));
    ui.set_version(env!("CARGO_PKG_VERSION").into());
    ui.set_seven_zip_version(bu_core::sevenzip::dll_version(&dll).into());

    let app = Rc::new(App {
        ui: ui.clone_strong(),
        paths: paths.clone(),
        settings,
        passwords: passwords_store,
        engine,
        watcher: RefCell::new(None),
        temp_passwords: Rc::new(VecModel::default()),
        results: Rc::new(VecModel::from(history.recent().iter().map(row_from_record).collect::<Vec<_>>())),
        watch_folders: Rc::new(VecModel::default()),
        password_rows: Rc::new(VecModel::default()),
        password_filter: RefCell::new(String::new()),
        deleted: RefCell::new(Vec::new()),
        remaining: RefCell::new(Vec::new()),
        progress: RefCell::new((0, 0)),
        dropped: RefCell::new(Vec::new()),
        password_version: Cell::new(0),
        item_password_version: Cell::new(0),
    });
    ui.set_temp_passwords(ModelRc::from(app.temp_passwords.clone()));
    ui.set_results(ModelRc::from(app.results.clone()));
    ui.set_watch_folders(ModelRc::from(app.watch_folders.clone()));
    ui.set_password_rows(ModelRc::from(app.password_rows.clone()));
    app.load_settings_into_ui();
    app.refresh_password_count();
    wire(&app);
    APP.with(|a| *a.borrow_mut() = Some(app.clone()));
    app.apply_watcher();
    if let Err(e) = unpacked {
        log(&paths, &format!("释放 7z.dll 失败：{e}"));
        app.show_error("7-Zip 释放失败，检查磁盘空间和安全软件后重新打开");
    }

    // 点 × 只隐藏到托盘，任务和监控照常进行；从托盘菜单「退出」才真正退出
    let a = app.clone();
    ui.window().on_close_requested(move || {
        a.save_window_size();
        slint::CloseRequestResponse::HideWindow
    });
    let tray = tray::Tray::new(APP_NAME, |action| {
        with_app(|a| match action {
            tray::TrayAction::Show => bring_to_front(&a.ui),
            tray::TrayAction::Exit => {
                if a.ui.window().is_visible() {
                    a.save_window_size();
                }
                a.engine.stop_now();
                let _ = a.ui.hide();
                let _ = slint::quit_event_loop();
            }
        })
    });

    ui.show().expect("无法显示窗口");
    wire_drop(&ui);
    if !startup.is_empty() {
        app.enqueue(startup, TaskSource::CommandLine);
    }
    if tray.is_some() {
        let _ = slint::run_event_loop_until_quit();
    } else {
        // 没有托盘图标时（非 Windows 或添加失败），关闭窗口即退出
        let _ = slint::run_event_loop();
        app.engine.stop_now();
    }
    drop(tray);
    APP.with(|a| a.borrow_mut().take());
    drop(instance);
}
