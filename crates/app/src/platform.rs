//! 和系统打交道的小功能：在资源管理器里打开、复制到剪贴板、打开网址。

use std::path::Path;
use std::process::Command;

#[cfg(windows)]
use std::os::windows::process::CommandExt;

fn explorer(arg: String) {
    #[cfg(windows)]
    {
        // explorer 的参数要原样传过去，不能被再加一层引号
        let _ = Command::new("explorer.exe").raw_arg(arg).spawn();
    }
    #[cfg(not(windows))]
    {
        let _ = Command::new("open").arg(arg.trim_start_matches("/select,").trim_matches('"')).spawn();
    }
}

/// 在资源管理器里显示并选中这个文件或文件夹；不存在时打开它所在的文件夹。
pub fn show_in_explorer(path: &Path) {
    if path.exists() {
        explorer(format!("/select,\"{}\"", path.display()));
    } else if let Some(dir) = path.parent().filter(|d| d.is_dir()) {
        explorer(format!("\"{}\"", dir.display()));
    }
}

/// 打开文件夹本身（而不是在上一级里选中它）。
pub fn open_folder(path: &Path) {
    if path.is_dir() {
        explorer(format!("\"{}\"", path.display()));
    } else {
        show_in_explorer(path);
    }
}

pub fn open_url(url: &str) {
    #[cfg(windows)]
    {
        let _ = Command::new("rundll32.exe").args(["url.dll,FileProtocolHandler", url]).spawn();
    }
    #[cfg(not(windows))]
    {
        let _ = Command::new("open").arg(url).spawn();
    }
}

/// 复制文本到剪贴板。
pub fn copy_text(text: &str) {
    #[cfg(windows)]
    unsafe {
        use windows_sys::Win32::System::DataExchange::{CloseClipboard, EmptyClipboard, OpenClipboard, SetClipboardData};
        use windows_sys::Win32::System::Memory::{GlobalAlloc, GlobalLock, GlobalUnlock, GMEM_MOVEABLE};
        const CF_UNICODETEXT: u32 = 13;
        let wide: Vec<u16> = text.encode_utf16().chain(std::iter::once(0)).collect();
        if OpenClipboard(std::ptr::null_mut()) == 0 {
            return;
        }
        EmptyClipboard();
        let h = GlobalAlloc(GMEM_MOVEABLE, wide.len() * 2);
        if !h.is_null() {
            let p = GlobalLock(h) as *mut u16;
            if !p.is_null() {
                std::ptr::copy_nonoverlapping(wide.as_ptr(), p, wide.len());
                GlobalUnlock(h);
                SetClipboardData(CF_UNICODETEXT, h);
            }
        }
        CloseClipboard();
    }
    #[cfg(not(windows))]
    {
        let _ = text;
    }
}
