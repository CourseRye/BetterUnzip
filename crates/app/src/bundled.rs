//! 7-Zip 装在 exe 里，分享时只需要一个文件。系统只能从磁盘加载 dll，所以启动时释放到 data 文件夹。

use std::io;
use std::path::{Path, PathBuf};

use bu_core::fileops::{ensure_file, AppPaths};
use bu_core::models::APP_NAME;

const DLL: &[u8] = include_bytes!("../../../7-Zip/7z.dll");
/// 7-Zip 的许可要求随附这份说明。
const LICENSE: &[u8] = include_bytes!("../../../7-Zip/License.txt");

fn unpack_to(dir: &Path) -> io::Result<PathBuf> {
    let dll = dir.join("7z.dll");
    ensure_file(&dll, DLL)?;
    let _ = ensure_file(&dir.join("License.txt"), LICENSE);
    Ok(dll)
}

/// 释放 7z.dll，返回它的路径。内容和自带的不同（旧版本或已损坏）时换成自带的；data 文件夹写不进去时放到系统临时文件夹。
pub fn unpack(paths: &AppPaths) -> io::Result<PathBuf> {
    unpack_to(&paths.seven_zip_dir()).or_else(|_| unpack_to(&std::env::temp_dir().join(APP_NAME).join("7-Zip")))
}
