//! 把临时文件夹中的解压结果整理后放到目标位置。

use std::collections::HashSet;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

use crate::fileops::{self, path_key};
use crate::models::TEMP_FOLDER_PREFIX;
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

/// 系统自动生成的文件，不是压缩包真正的内容：Mac 打包时带上的 __MACOSX、.DS_Store，Windows 的缩略图缓存等。
fn is_system_junk(path: &Path) -> bool {
    let name = path.file_name().map(|n| n.to_string_lossy().to_lowercase()).unwrap_or_default();
    ["__macosx", ".ds_store", "thumbs.db", "desktop.ini"].contains(&name.as_str())
}

/// 从 dir 开始逐层往下找：某层只有一个文件夹就继续进入，直到遇到含多个项目的文件夹或单个文件。
/// 系统自动生成的文件不算项目，否则 Mac 打的包总会留下空壳文件夹。
pub fn first_multi_item_path(dir: &Path) -> io::Result<PathBuf> {
    let mut current = dir.to_path_buf();
    loop {
        let children: Vec<PathBuf> = fileops::children(&current)?.into_iter().filter(|p| !is_system_junk(p)).collect();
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

/// 文件夹里除了这些文件（压缩包自己的各个分卷），是否没有别的内容。
pub fn contains_only(dir: &Path, members: &[PathBuf]) -> bool {
    let own: HashSet<String> = members.iter().map(|p| path_key(p)).collect();
    fileops::children(dir).is_ok_and(|list| {
        list.iter().all(|p| {
            let temp = p.file_name().is_some_and(|n| n.to_string_lossy().starts_with(TEMP_FOLDER_PREFIX));
            temp || is_system_junk(p) || own.contains(&path_key(p))
        })
    })
}

/// 结果总是放进与压缩包同名的文件夹（已存在时自动编号），返回这个文件夹。
/// 整理：去掉一层套一层的空壳文件夹，例如 资料/外层/中间/{x,y} 变成 资料/{x,y}。
/// 平铺：所有文件放到同一层，子文件夹删除，重名的自动编号。
/// `track` 是临时文件夹里需要跟踪的文件，返回值的第二项是它们移动后的新路径。
pub fn place(temp_dir: &Path, target_dir: &Path, title: &str, mode: LayoutMode, track: &[PathBuf]) -> io::Result<(PathBuf, Vec<PathBuf>)> {
    place_in(temp_dir, &new_dest(target_dir, title)?, mode, track)
}

/// 新建与压缩包同名的文件夹，已存在时自动编号。
pub fn new_dest(target_dir: &Path, title: &str) -> io::Result<PathBuf> {
    fs::create_dir_all(target_dir)?;
    let title = fileops::sanitize_folder_name(title);
    loop {
        let dest = target_dir.join(fileops::unique_name(target_dir, &title, true));
        match fs::create_dir(&dest) {
            // 两个压缩包同时解压时，名字可能刚被另一个用掉，换下一个
            Err(e) if e.kind() == io::ErrorKind::AlreadyExists => {}
            r => return r.map(|()| dest),
        }
    }
}

/// 同 place，但直接放进 dest，不再新建同名文件夹。
pub fn place_in(temp_dir: &Path, dest: &Path, mode: LayoutMode, track: &[PathBuf]) -> io::Result<(PathBuf, Vec<PathBuf>)> {
    let dest = dest.to_path_buf();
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

#[cfg(test)]
mod tests {
    use super::*;

    fn write(p: PathBuf) {
        fs::create_dir_all(p.parent().unwrap()).unwrap();
        fs::write(p, b"x").unwrap();
    }

    #[test]
    fn shells_are_removed() {
        let work = std::env::temp_dir().join(format!("bu-layout-{}", std::process::id()));
        let _ = fs::remove_dir_all(&work);
        let run = |name: &str, files: &[&str]| {
            let temp = work.join(name).join("temp");
            files.iter().for_each(|f| write(temp.join(f)));
            place(&temp, &work.join(name), "X", LayoutMode::Tidy, &[]).unwrap().0
        };
        // 一层套一层，只有最里面有内容
        assert!(run("chain", &["X1/X2/X3.pdf"]).join("X3.pdf").is_file());
        // Mac 打的包：__MACOSX 和 .DS_Store 不算项目
        let d = run("mac", &["X1/X2/a.pdf", "X1/X2/b/c.pdf", "X1/.DS_Store", "__MACOSX/X1/._X2"]);
        assert!(d.join("a.pdf").is_file() && d.join("b/c.pdf").is_file());
        assert!(!d.join("X1").exists() && !d.join("__MACOSX").exists());
        // 含多个项目就停止，里面的结构不变
        let d = run("multi", &["X1/a.pdf", "X1/X2/X3/b.pdf"]);
        assert!(d.join("a.pdf").is_file() && d.join("X2/X3/b.pdf").is_file());
        // 只有系统文件时原样保留，不会丢
        assert!(run("junk", &["Thumbs.db"]).join("Thumbs.db").is_file());

        let only = work.join("only");
        write(only.join("in.7z.001"));
        write(only.join("in.7z.002"));
        let members = [only.join("in.7z.001"), only.join("in.7z.002")];
        write(only.join(format!("{TEMP_FOLDER_PREFIX}1")).join("t"));
        assert!(contains_only(&only, &members));
        write(only.join("别的.pdf"));
        assert!(!contains_only(&only, &members));
        let _ = fs::remove_dir_all(&work);
    }
}
