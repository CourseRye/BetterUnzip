//! 处理历史：首页只列最近 50 条，文件也只保留这么多。

use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use chrono::{DateTime, Local};
use serde::{Deserialize, Serialize};

use crate::models::{ArchiveItem, ArchiveMode, ResultKind, ResultState};

pub const RECENT_COUNT: usize = 50;

/// 一条处理历史。
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct HistoryRecord {
    pub time: DateTime<Local>,
    pub file_path: PathBuf,
    pub result_text: String,
    pub state: ResultState,
    #[serde(default)]
    pub needs_password: bool,
    #[serde(default)]
    pub password: String,
    #[serde(default)]
    pub extract_path: Option<PathBuf>,
    #[serde(default)]
    pub mode: ArchiveMode,
    #[serde(default)]
    pub detail: String,
    #[serde(default)]
    pub source_recycled: bool,
}

impl HistoryRecord {
    pub fn from_item(item: &ArchiveItem, mode: ArchiveMode) -> Self {
        Self {
            time: item.finished_at.unwrap_or_else(Local::now),
            file_path: item.file_path.clone(),
            result_text: item.result.text(),
            state: item.result.state(),
            needs_password: item.result.kind == ResultKind::WrongPassword,
            password: item.result.password_text(),
            extract_path: item.extract_path.clone(),
            mode,
            detail: item.detail_text(),
            source_recycled: item.source_recycled,
        }
    }
}

/// 历史记录保存为 JSON Lines，追加写入；读入时只留最新的 50 条。
pub struct HistoryStore {
    path: PathBuf,
    /// 按时间倒序。
    records: Mutex<Vec<HistoryRecord>>,
}

impl HistoryStore {
    pub fn new(path: &Path) -> Self {
        let mut records: Vec<HistoryRecord> = fs::read_to_string(path)
            .unwrap_or_default()
            .lines()
            .filter_map(|l| serde_json::from_str(l).ok())
            .collect();
        records.sort_by(|a, b| b.time.cmp(&a.time));
        let trimmed = records.len() > RECENT_COUNT;
        records.truncate(RECENT_COUNT);
        let store = Self { path: path.to_path_buf(), records: Mutex::new(records) };
        if trimmed {
            store.rewrite(&store.records.lock().unwrap());
        }
        store
    }

    /// 最近的记录，新的在前。
    pub fn recent(&self) -> Vec<HistoryRecord> {
        self.records.lock().unwrap().iter().take(RECENT_COUNT).cloned().collect()
    }

    pub fn add(&self, record: HistoryRecord) {
        let mut list = self.records.lock().unwrap();
        let i = list.iter().position(|r| r.time <= record.time).unwrap_or(list.len());
        list.insert(i, record.clone());
        if list.len() > RECENT_COUNT * 2 {
            list.truncate(RECENT_COUNT);
            self.rewrite(&list);
            return;
        }
        if let Some(dir) = self.path.parent() {
            let _ = fs::create_dir_all(dir);
        }
        if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(&self.path) {
            if let Ok(line) = serde_json::to_string(&record) {
                let _ = writeln!(f, "{line}");
            }
        }
        list.truncate(RECENT_COUNT * 2);
    }

    fn rewrite(&self, list: &[HistoryRecord]) {
        let mut text = String::new();
        for r in list.iter().rev() {
            if let Ok(line) = serde_json::to_string(r) {
                text.push_str(&line);
                text.push('\n');
            }
        }
        let temp = self.path.with_extension("jsonl.tmp");
        if fs::write(&temp, text).is_ok() {
            let _ = fs::rename(&temp, &self.path);
        }
    }
}
