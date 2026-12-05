//! 把临时文件夹中的解压结果整理后放到目标位置。

use std::collections::HashSet;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

use crate::fileops::{self, path_key};
use crate::naming::natural_path_cmp;

/// 解压后的整理方式。两种都会放进与压缩包同名的文件夹。
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize, Default)]
pub enum LayoutMode {
    /// 去掉只套了一层又一层的空壳文件夹，保留真正的目录结构。
    #[default]
    Tidy,
    /// 所有文件拉到同一层，子文件夹删除，重名的自动编号。
    Flatten,
}

/// 从 dir 开始逐层往下找：某层只有一个文件夹就继续进入，直到遇到含多个项目的文件夹或单个文件。
pub fn first_multi_item_path(dir: &Path) -> io::Result<PathBuf> {
    let mut current = dir.to_path_buf();
    loop {
        let children = fileops::children(&current)?;
        if children.len() != 1 {
            return Ok(current);
        }
        let only = children.into_iter().next().unwrap();
        if !only.is_dir() {
            return Ok(only);
        }
        current = only;
    }
}

/// 结果总是放进与压缩包同名的文件夹（已存在时自动编号），返回这个文件夹。
/// 整理：去掉一层套一层的空壳文件夹，例如 资料/外层/中间/{x,y} 变成 资料/{x,y}。
/// 平铺：所有文件放到同一层，子文件夹删除，重名的自动编号。
/// `track` 是临时文件夹里需要跟踪的文件，返回值的第二项是它们移动后的新路径。
pub fn place(temp_dir: &Path, target_dir: &Path, title: &str, mode: LayoutMode, track: &[PathBuf]) -> io::Result<(PathBuf, Vec<PathBuf>)> {
    fs::create_dir_all(target_dir)?;
    let name = fileops::unique_name(target_dir, &fileops::sanitize_folder_name(title), true);
    let dest = target_dir.join(name);
    fs::create_dir_all(&dest)?;
    let tracked: HashSet<String> = track.iter().map(|p| path_key(p)).collect();
    let mut moved = Vec::new();

    if mode == LayoutMode::Flatten {
        let mut files = fileops::walk_files(temp_dir);
        files.sort_by(|a, b| natural_path_cmp(a, b));
        for file in files {
            let to = fileops::move_into(&file, &dest)?;
            if tracked.contains(&path_key(&file)) {
                moved.push(to);
            }
        }
        return Ok((dest, moved));
    }

    let content = first_multi_item_path(temp_dir)?;
    // 每一项移到了哪里，用来推算被跟踪的文件的新位置
    let mut map: Vec<(PathBuf, PathBuf)> = Vec::new();
    if content.is_file() {
        let to = fileops::move_into(&content, &dest)?;
        map.push((content, to));
    } else {
        let mut list = fileops::children(&content)?;
        list.sort_by(|a, b| natural_path_cmp(a, b));
        for child in list {
            let to = fileops::move_into(&child, &dest)?;
            map.push((child, to));
        }
    }
    if !tracked.is_empty() {
        let sep = std::path::MAIN_SEPARATOR;
        for path in track {
            let key = path_key(path);
            for (from, to) in &map {
                let fk = path_key(from);
                if key == fk {
                    moved.push(to.clone());
                    break;
                }
                let prefix = format!("{fk}{sep}");
                if key.starts_with(&prefix) {
                    // 键是小写的，按原路径的字符数截出相对部分，保留原来的大小写
                    let full = fileops::full_path(path).to_string_lossy().to_string();
                    let from_full = fileops::full_path(from).to_string_lossy().to_string();
                    let skip = from_full.trim_end_matches(['\\', '/']).chars().count() + 1;
                    let rel: String = full.chars().skip(skip).collect();
                    moved.push(to.join(rel));
                    break;
                }
            }
        }
    }
    Ok((dest, moved))
}
