//! 设置项与保存。

use std::path::{Path, PathBuf};
use std::sync::Mutex;

use serde::{Deserialize, Serialize};

use crate::fileops::{read_json, write_json_atomic};
use crate::layout::LayoutMode;

/// 全部设置项。界面上能改的只有这几项，其余行为由程序自动决定。
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct AppSettings {
    pub layout: LayoutMode,
    /// 解压出的压缩包继续解压。
    pub extract_nested: bool,
    pub filter_enabled: bool,
    pub filter_rules: Vec<String>,
    pub watch_enabled: bool,
    pub watch_folders: Vec<String>,
    pub window_width: u32,
    pub window_height: u32,
    /// 窗口始终置顶。
    pub pinned: bool,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            layout: LayoutMode::Tidy,
            extract_nested: true,
            filter_enabled: false,
            filter_rules: vec!["*.txt".into(), "*.html".into()],
            watch_enabled: false,
            watch_folders: Vec::new(),
            window_width: 520,
            window_height: 640,
            pinned: false,
        }
    }
}

/// 设置的读取与保存，线程安全。
pub struct SettingsStore {
    path: PathBuf,
    current: Mutex<AppSettings>,
}

impl SettingsStore {
    pub fn new(path: &Path) -> Self {
        let current = read_json::<AppSettings>(path).unwrap_or_default();
        Self { path: path.to_path_buf(), current: Mutex::new(current) }
    }

    /// 当前设置的副本。任务开始时取一份，处理中途修改设置不会影响正在处理的文件。
    pub fn snapshot(&self) -> AppSettings {
        self.current.lock().unwrap().clone()
    }

    pub fn update(&self, change: impl FnOnce(&mut AppSettings)) {
        let mut s = self.current.lock().unwrap();
        change(&mut s);
        let _ = write_json_atomic(&self.path, &*s);
    }
}
