//! 从拖入的路径中收集文件、识别压缩文件并按分卷分组。

use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::{Path, PathBuf};

use crate::embedded;
use crate::fileops::{full_path, path_key};
use crate::models::{ArchiveItem, ArchiveRole, TEMP_FOLDER_PREFIX};
use crate::naming::{self, natural_path_cmp, Signature};

/// 展开路径：文件夹递归取出全部文件，忽略本程序的临时解压文件夹。
pub fn expand_paths<P: AsRef<Path>>(paths: &[P]) -> Vec<PathBuf> {
    let mut result = Vec::new();
    let mut seen = HashSet::new();
    for raw in paths {
        let raw = raw.as_ref().to_string_lossy();
        let trimmed = raw.trim().trim_matches('"');
        if trimmed.is_empty() {
            continue;
        }
        let path = full_path(Path::new(trimmed));
        if path.is_file() {
            if seen.insert(path_key(&path)) {
                result.push(path);
            }
        } else if path.is_dir() {
            for f in enumerate_files(&path) {
                if seen.insert(path_key(&f)) {
                    result.push(f);
                }
            }
        }
    }
    result
}

/// 深度优先，同一文件夹内的文件按自然顺序在前，子文件夹在后。
fn enumerate_files(dir: &Path) -> Vec<PathBuf> {
    let mut out = Vec::new();
    let mut stack = vec![dir.to_path_buf()];
    while let Some(current) = stack.pop() {
        let Ok(rd) = fs::read_dir(&current) else { continue };
        let mut files = Vec::new();
        let mut dirs = Vec::new();
        for e in rd.flatten() {
            match e.file_type() {
                Ok(t) if t.is_dir() => dirs.push(e.path()),
                Ok(_) => files.push(e.path()),
                Err(_) => {}
            }
        }
        files.sort_by(|a, b| natural_path_cmp(a, b));
        out.extend(files);
        dirs.sort_by(|a, b| natural_path_cmp(b, a));
        for d in dirs {
            let name = d.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default();
            if !name.starts_with(TEMP_FOLDER_PREFIX) {
                stack.push(d);
            }
        }
    }
    out
}

fn name_of(p: &Path) -> String {
    p.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default()
}

/// 判断文件是否需要作为压缩包处理：扩展名是压缩格式，或者文件开头就是压缩数据（扩展名被改过也能认出），
/// 或者是后面拼了压缩包的视频。
/// docx、apk 这类内部是 zip 结构的文件一律排除。
pub fn is_archive(file: &Path) -> bool {
    let name = name_of(file);
    if naming::is_excluded(&name) {
        return false;
    }
    if naming::is_archive_by_name(&name) {
        return true;
    }
    naming::detect_file(file) != Signature::None || embedded::find_in_file(file).is_some()
}

/// 把分卷归组，每组只保留首个分卷作为处理对象，并从所在目录补齐缺少的分卷。
pub fn group(archives: &[PathBuf]) -> Vec<ArchiveItem> {
    let mut items = Vec::new();
    let mut normal = Vec::new();
    let mut groups: HashMap<String, (PathBuf, Vec<PathBuf>)> = HashMap::new();
    let mut order: Vec<String> = Vec::new();
    let mut dirs: Vec<PathBuf> = Vec::new();

    let mut add = |groups: &mut HashMap<String, (PathBuf, Vec<PathBuf>)>, first: PathBuf, file: &Path| -> bool {
        let key = path_key(&first);
        let is_new = !groups.contains_key(&key);
        let entry = groups.entry(key.clone()).or_insert_with(|| (first, Vec::new()));
        let fk = path_key(file);
        if !entry.1.iter().any(|m| path_key(m) == fk) {
            entry.1.push(file.to_path_buf());
        }
        if is_new {
            order.push(key);
        }
        is_new
    };

    for file in archives {
        let Some(first) = naming::guess_first_volume(&name_of(file)) else {
            normal.push(file.clone());
            continue;
        };
        let dir = file.parent().map(Path::to_path_buf).unwrap_or_default();
        add(&mut groups, dir.join(first), file);
        if !dirs.iter().any(|d| path_key(d) == path_key(&dir)) {
            dirs.push(dir);
        }
    }

    // 补齐同目录下属于同一组、但没有被拖入的分卷
    for dir in &dirs {
        let Ok(rd) = fs::read_dir(dir) else { continue };
        let mut siblings: Vec<PathBuf> = rd.flatten().filter(|e| e.file_type().map(|t| t.is_file()).unwrap_or(false)).map(|e| e.path()).collect();
        siblings.sort_by(|a, b| natural_path_cmp(a, b));
        for path in siblings {
            let Some(first) = naming::guess_first_volume(&name_of(&path)) else { continue };
            let key = path_key(&dir.join(first));
            if let Some((_, members)) = groups.get_mut(&key) {
                let pk = path_key(&path);
                if !members.iter().any(|m| path_key(m) == pk) {
                    members.push(path);
                }
            }
        }
    }

    for file in normal {
        items.push(ArchiveItem::new(file.clone(), ArchiveRole::Normal, vec![file]));
    }
    for key in order {
        let (first_path, mut members) = groups.remove(&key).unwrap();
        members.sort_by(|a, b| natural_path_cmp(a, b));
        // 首个分卷排在最前，便于删除、移动时保持顺序
        if let Some(i) = members.iter().position(|m| path_key(m) == key) {
            let f = members.remove(i);
            members.insert(0, f);
        }
        let role = if members.len() > 1 { ArchiveRole::VolumeFirst } else { ArchiveRole::Normal };
        items.push(ArchiveItem::new(first_path, role, members));
    }
    items
}
