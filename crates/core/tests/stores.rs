//! 不依赖 7-Zip 的存储测试，任何系统都能跑。

use std::path::PathBuf;

use bu_core::history::{HistoryRecord, HistoryStore, RECENT_COUNT};
use bu_core::layout::LayoutMode;
use bu_core::models::{ArchiveMode, ResultState};
use bu_core::passwords::PasswordStore;
use bu_core::settings::SettingsStore;
use chrono::{Duration, Local};

fn work(name: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("bu-stores-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&d);
    std::fs::create_dir_all(&d).unwrap();
    d
}

#[test]
fn password_store_order_and_persist() {
    let w = work("pw");
    let path = w.join("p.json");
    let store = PasswordStore::new(&path, &w.join("bk"));
    store.add(&["a".into(), "b".into(), "c".into()]);
    store.increase_use_count(&["c".into()]);
    store.increase_use_count(&["c".into(), "b".into()]);
    let reopened = PasswordStore::new(&path, &w.join("bk"));
    assert_eq!(reopened.ordered().join(","), "c,b,a");
    reopened.delete(&["a".into()]);
    assert_eq!(PasswordStore::new(&path, &w.join("bk")).count(), 2);
    assert_eq!(std::fs::read_dir(w.join("bk")).unwrap().count(), 1, "删除前应备份");
}

#[test]
fn history_keeps_latest() {
    let w = work("history");
    let path = w.join("history.jsonl");
    let h = HistoryStore::new(&path);
    let start = Local::now() - Duration::days(3);
    for i in 0..(RECENT_COUNT + 30) {
        h.add(HistoryRecord {
            time: start + Duration::minutes(i as i64),
            file_path: PathBuf::from(format!("D:/x/{i}.zip")),
            result_text: "成功".into(),
            state: ResultState::Success,
            needs_password: false,
            password: String::new(),
            extract_path: None,
            mode: ArchiveMode::Extract,
            detail: String::new(),
            source_recycled: false,
        });
    }
    let recent = h.recent();
    assert_eq!(recent.len(), RECENT_COUNT);
    assert_eq!(recent[0].file_path, PathBuf::from(format!("D:/x/{}.zip", RECENT_COUNT + 29)), "最新的在最前");
    let again = HistoryStore::new(&path).recent();
    assert_eq!(again, recent, "重新读文件结果一样");
    let lines = std::fs::read_to_string(&path).unwrap().lines().count();
    assert!(lines <= RECENT_COUNT * 2, "文件不会无限增长：{lines} 行");
}

#[test]
fn settings_persist_and_old_file() {
    let w = work("settings");
    let path = w.join("s.json");
    let store = SettingsStore::new(&path);
    store.update(|s| {
        s.layout = LayoutMode::Flatten;
        s.filter_rules.push("广告.*".into());
        assert!(!s.pinned, "默认不置顶");
        s.pinned = true;
    });
    let again = SettingsStore::new(&path).snapshot();
    assert_eq!(again.layout, LayoutMode::Flatten);
    assert_eq!(again.filter_rules.join("|"), "*.txt|*.html|广告.*");
    assert!(!again.filter_enabled);
    assert!(again.pinned);
    assert!(std::fs::read_to_string(&path).unwrap().contains("\"Flatten\""), "枚举应以文本保存");

    // C# 版的设置文件：认得的项保留，其余用默认值
    let old = w.join("old.json");
    std::fs::write(&old, r#"{"RunMode":"Test","ExtractNested":false,"Layout":"Tidy","WatchFolders":["D:\\dl"],"Unknown":1}"#).unwrap();
    let s = SettingsStore::new(&old).snapshot();
    assert!(!s.extract_nested);
    assert!(!s.pinned, "旧设置文件没有这一项，按不置顶处理");
    assert_eq!(s.watch_folders, vec!["D:\\dl".to_string()]);
}

#[test]
fn ensure_file_replaces_only_when_different() {
    let dir = std::env::temp_dir().join(format!("bu-ensure-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    let file = dir.join("7-Zip").join("7z.dll");
    bu_core::fileops::ensure_file(&file, b"new").unwrap();
    assert_eq!(std::fs::read(&file).unwrap(), b"new", "没有时写入");
    let time = std::fs::metadata(&file).unwrap().modified().unwrap();
    std::thread::sleep(std::time::Duration::from_millis(50));
    bu_core::fileops::ensure_file(&file, b"new").unwrap();
    assert_eq!(std::fs::metadata(&file).unwrap().modified().unwrap(), time, "一致时不写");
    std::fs::write(&file, b"old").unwrap();
    bu_core::fileops::ensure_file(&file, b"new").unwrap();
    assert_eq!(std::fs::read(&file).unwrap(), b"new", "不同时替换");
    assert_eq!(std::fs::read_dir(dir.join("7-Zip")).unwrap().count(), 1, "不留临时文件");
    let _ = std::fs::remove_dir_all(&dir);
}
