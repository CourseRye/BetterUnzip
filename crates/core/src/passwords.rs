//! 密码本：以 JSON 保存，格式与 C# 版相同（passwords.json），覆盖更新后直接可用。

use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use chrono::{DateTime, Local, NaiveDateTime, TimeZone};
use serde::{Deserialize, Deserializer, Serialize};

use crate::fileops::{read_json, write_json_atomic};
use crate::models::FAKE_PASSWORD;

/// 密码本中的一条记录。字段名与 C# 版一致。
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct PasswordEntry {
    pub password: String,
    #[serde(default = "Local::now", deserialize_with = "flexible_time")]
    pub add_time: DateTime<Local>,
    #[serde(default = "Local::now", deserialize_with = "flexible_time")]
    pub last_use_time: DateTime<Local>,
    #[serde(default)]
    pub use_count: i64,
}

impl PasswordEntry {
    pub fn new(password: &str) -> Self {
        let now = Local::now();
        Self { password: password.to_string(), add_time: now, last_use_time: now, use_count: 0 }
    }
}

/// C# 写出的时间可能带时区（2025-01-02T03:04:05.1234567+08:00），也可能不带。
fn flexible_time<'de, D: Deserializer<'de>>(d: D) -> Result<DateTime<Local>, D::Error> {
    let s = String::deserialize(d)?;
    if let Ok(t) = DateTime::parse_from_rfc3339(&s) {
        return Ok(t.with_timezone(&Local));
    }
    if let Ok(n) = NaiveDateTime::parse_from_str(&s, "%Y-%m-%dT%H:%M:%S%.f") {
        if let Some(t) = Local.from_local_datetime(&n).earliest() {
            return Ok(t);
        }
    }
    Ok(Local::now())
}

struct Inner {
    entries: HashMap<String, PasswordEntry>,
    ordered: Option<Vec<String>>,
}

/// 密码本。排序规则与旧版一致：使用次数多的在前，次数相同按最后使用时间。
pub struct PasswordStore {
    path: PathBuf,
    backup_dir: PathBuf,
    inner: Mutex<Inner>,
}

impl PasswordStore {
    pub fn new(path: &Path, backup_dir: &Path) -> Self {
        let mut entries = HashMap::new();
        if let Some(list) = read_json::<Vec<PasswordEntry>>(path) {
            for e in list.into_iter().filter(|e| !e.password.is_empty()) {
                entries.insert(e.password.clone(), e);
            }
        }
        Self {
            path: path.to_path_buf(),
            backup_dir: backup_dir.to_path_buf(),
            inner: Mutex::new(Inner { entries, ordered: None }),
        }
    }

    pub fn count(&self) -> usize {
        self.inner.lock().unwrap().entries.len()
    }

    fn ordered_locked(inner: &mut Inner) -> Vec<String> {
        if inner.ordered.is_none() {
            let mut list: Vec<&PasswordEntry> = inner.entries.values().collect();
            list.sort_by(|a, b| b.use_count.cmp(&a.use_count).then(b.last_use_time.cmp(&a.last_use_time)).then(a.password.cmp(&b.password)));
            inner.ordered = Some(list.into_iter().map(|e| e.password.clone()).collect());
        }
        inner.ordered.clone().unwrap()
    }

    /// 全部密码，按优先级排好。
    pub fn ordered(&self) -> Vec<String> {
        Self::ordered_locked(&mut self.inner.lock().unwrap())
    }

    pub fn entries(&self) -> Vec<PasswordEntry> {
        let mut inner = self.inner.lock().unwrap();
        let order = Self::ordered_locked(&mut inner);
        order.iter().map(|p| inner.entries[p].clone()).collect()
    }

    pub fn contains(&self, password: &str) -> bool {
        self.inner.lock().unwrap().entries.contains_key(password)
    }

    /// 添加密码，已存在的只更新最后使用时间。返回新增的数量。
    pub fn add(&self, passwords: &[String]) -> usize {
        let mut inner = self.inner.lock().unwrap();
        let mut added = 0;
        for pw in passwords {
            if pw.is_empty() || pw == FAKE_PASSWORD {
                continue;
            }
            match inner.entries.get_mut(pw) {
                Some(e) => e.last_use_time = Local::now(),
                None => {
                    inner.entries.insert(pw.clone(), PasswordEntry::new(pw));
                    added += 1;
                }
            }
        }
        self.save_locked(&mut inner);
        added
    }

    /// 导入带使用次数的记录（本程序导出的 json 或删除后撤销）。
    pub fn import(&self, entries: &[PasswordEntry]) {
        let mut inner = self.inner.lock().unwrap();
        for e in entries.iter().filter(|e| !e.password.is_empty() && e.password != FAKE_PASSWORD) {
            match inner.entries.get_mut(&e.password) {
                Some(x) => {
                    x.use_count = x.use_count.max(e.use_count);
                    x.last_use_time = x.last_use_time.max(e.last_use_time);
                    x.add_time = x.add_time.min(e.add_time);
                }
                None => {
                    inner.entries.insert(e.password.clone(), e.clone());
                }
            }
        }
        self.save_locked(&mut inner);
    }

    pub fn increase_use_count(&self, passwords: &[String]) {
        let mut inner = self.inner.lock().unwrap();
        for pw in passwords {
            if pw.is_empty() || pw == FAKE_PASSWORD {
                continue;
            }
            let e = inner.entries.entry(pw.clone()).or_insert_with(|| PasswordEntry::new(pw));
            e.use_count += 1;
            e.last_use_time = Local::now();
        }
        self.save_locked(&mut inner);
    }

    pub fn delete(&self, passwords: &[String]) {
        let mut inner = self.inner.lock().unwrap();
        self.backup();
        for pw in passwords {
            inner.entries.remove(pw);
        }
        self.save_locked(&mut inner);
    }

    /// 每行一个密码，按优先级。
    pub fn export_text(&self) -> String {
        self.ordered().join("\r\n")
    }

    /// 修改密码本前备份一份，最多保留 20 份。
    fn backup(&self) {
        if !self.path.exists() || fs::create_dir_all(&self.backup_dir).is_err() {
            return;
        }
        let name = format!("passwords_{}.json", Local::now().format("%Y-%m-%d_%H.%M.%S%.3f"));
        let _ = fs::copy(&self.path, self.backup_dir.join(name));
        if let Ok(rd) = fs::read_dir(&self.backup_dir) {
            let mut list: Vec<PathBuf> = rd
                .flatten()
                .map(|e| e.path())
                .filter(|p| p.file_name().map(|n| n.to_string_lossy().starts_with("passwords_")).unwrap_or(false))
                .collect();
            list.sort();
            list.reverse();
            for old in list.into_iter().skip(20) {
                let _ = fs::remove_file(old);
            }
        }
    }

    fn save_locked(&self, inner: &mut Inner) {
        inner.ordered = None;
        let mut list: Vec<&PasswordEntry> = inner.entries.values().collect();
        list.sort_by(|a, b| a.add_time.cmp(&b.add_time).then(a.password.cmp(&b.password)));
        let _ = write_json_atomic(&self.path, &list);
    }
}

/// 解析用户输入或文本文件里的密码。与旧版一致：每行一个；两端有空格时，原样和去空格后的版本都加入。
pub fn parse_text(text: &str) -> Vec<String> {
    let mut result: Vec<String> = Vec::new();
    for raw in text.replace('\r', "").split('\n') {
        if raw.trim().is_empty() {
            continue;
        }
        if !result.iter().any(|r| r == raw) {
            result.push(raw.to_string());
        }
    }
    for raw in result.clone() {
        let t = raw.trim().to_string();
        if !result.contains(&t) {
            result.push(t);
        }
    }
    result
}

/// 用户在输入框里输入的密码：按行拆开，去掉两端空格。
pub fn parse_input(text: &str) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    for p in parse_text(text) {
        let t = p.trim().to_string();
        if !t.is_empty() && !out.contains(&t) {
            out.push(t);
        }
    }
    out
}

/// 读取文本文件，优先 UTF-8，失败时按 GBK。
pub fn read_text_file(file: &Path) -> std::io::Result<String> {
    let bytes = fs::read(file)?;
    let bytes = bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(&bytes);
    Ok(match std::str::from_utf8(bytes) {
        Ok(s) => s.to_string(),
        Err(_) => encoding_rs::GBK.decode(bytes).0.into_owned(),
    })
}

/// 从文件导入密码的结果。
pub enum Imported {
    /// 本程序导出的 json 密码本，带使用次数。
    Entries(Vec<PasswordEntry>),
    /// 只有密码。
    Passwords(Vec<String>),
}

/// 读取用户选的密码文件：本程序的 json 密码本、ini 的各节名、或每行一个密码的文本。
pub fn read_password_file(file: &Path) -> std::io::Result<Imported> {
    let ext = file.extension().map(|e| e.to_string_lossy().to_lowercase()).unwrap_or_default();
    let text = read_text_file(file)?;
    if ext == "json" {
        if let Ok(list) = serde_json::from_str::<Vec<PasswordEntry>>(&text) {
            return Ok(Imported::Entries(list));
        }
    }
    if ext == "ini" {
        let sections: Vec<String> = text
            .replace('\r', "")
            .split('\n')
            .map(str::trim)
            .filter(|t| t.starts_with('[') && t.ends_with(']') && t.len() > 2)
            .map(|t| t[1..t.len() - 1].to_string())
            .collect();
        if !sections.is_empty() {
            return Ok(Imported::Passwords(sections));
        }
    }
    Ok(Imported::Passwords(parse_input(&text)))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn trims_and_keeps_raw() {
        let r = parse_text(" a \r\nb\n\n b");
        assert_eq!(r, vec![" a ", "b", " b", "a"]);
        assert_eq!(parse_input(" a \nb\n b"), vec!["a", "b"]);
    }

    #[test]
    fn reads_csharp_json() {
        let json = r#"[{"Password":"123","AddTime":"2024-05-01T10:00:00.1234567+08:00","LastUseTime":"2024-05-02T10:00:00","UseCount":3},{"Password":"x","UseCount":0}]"#;
        let list: Vec<PasswordEntry> = serde_json::from_str(json).unwrap();
        assert_eq!(list[0].use_count, 3);
        assert_eq!(list[1].password, "x");
    }
}
