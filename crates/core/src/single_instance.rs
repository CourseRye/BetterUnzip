//! 单实例：第二次启动时把参数通过命名管道转给已运行的程序，然后退出。

use std::path::{Path, PathBuf};

/// 把相对路径转为绝对路径，保证已运行的程序能找到文件。
pub fn normalize_args(args: &[String], working_dir: &Path) -> Vec<PathBuf> {
    args.iter()
        .filter(|a| !a.trim().is_empty())
        .map(|a| {
            let p = Path::new(a.trim().trim_matches('"'));
            if p.is_absolute() { p.to_path_buf() } else { working_dir.join(p) }
        })
        .collect()
}

/// 主实例持有它；丢弃时释放。
pub struct SingleInstance {
    #[cfg(windows)]
    mutex: isize,
}

#[cfg(windows)]
mod win {
    use std::ffi::c_void;
    use std::path::PathBuf;
    use std::ptr::{null, null_mut};

    use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, ERROR_ALREADY_EXISTS, ERROR_PIPE_CONNECTED, GENERIC_WRITE, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Storage::FileSystem::{CreateFileW, ReadFile, WriteFile, OPEN_EXISTING, PIPE_ACCESS_INBOUND};
    use windows_sys::Win32::System::Pipes::{ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, WaitNamedPipeW, PIPE_READMODE_BYTE, PIPE_TYPE_BYTE, PIPE_WAIT};
    use windows_sys::Win32::System::Threading::CreateMutexW;

    fn w(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    fn user() -> String {
        std::env::var("USERNAME").unwrap_or_default()
    }

    pub fn pipe_name(name: &str) -> String {
        format!(r"\\.\pipe\{name}.pipe.{}", user())
    }

    /// 返回 (互斥量句柄, 是否新建)。
    pub fn create_mutex(name: &str) -> (isize, bool) {
        let n = w(&format!("{name}.mutex.{}", user()));
        unsafe {
            let h = CreateMutexW(null(), 1, n.as_ptr());
            let existed = GetLastError() == ERROR_ALREADY_EXISTS;
            (h as isize, !h.is_null() && !existed)
        }
    }

    pub fn close(h: isize) {
        if h != 0 {
            unsafe { CloseHandle(h as *mut c_void) };
        }
    }

    pub fn forward(name: &str, args: &[PathBuf]) -> bool {
        let pipe = w(&pipe_name(name));
        let text: String = args.iter().map(|a| format!("{}\n", a.display())).collect();
        for _ in 0..10 {
            unsafe {
                let h = CreateFileW(pipe.as_ptr(), GENERIC_WRITE, 0, null(), OPEN_EXISTING, 0, null_mut());
                if h != INVALID_HANDLE_VALUE {
                    let mut written = 0u32;
                    let bytes = text.as_bytes();
                    let ok = bytes.is_empty() || WriteFile(h, bytes.as_ptr(), bytes.len() as u32, &mut written, null_mut()) != 0;
                    CloseHandle(h);
                    return ok;
                }
                WaitNamedPipeW(pipe.as_ptr(), 500);
            }
            std::thread::sleep(std::time::Duration::from_millis(200));
        }
        false
    }

    pub fn listen(name: &str, on_args: Box<dyn Fn(Vec<PathBuf>) + Send>) {
        let pipe = w(&pipe_name(name));
        let _ = std::thread::Builder::new().name("single-instance".into()).spawn(move || loop {
            unsafe {
                let h = CreateNamedPipeW(pipe.as_ptr(), PIPE_ACCESS_INBOUND, PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT, 1, 0, 1 << 16, 0, null());
                if h == INVALID_HANDLE_VALUE {
                    std::thread::sleep(std::time::Duration::from_millis(500));
                    continue;
                }
                let connected = ConnectNamedPipe(h, null_mut()) != 0 || GetLastError() == ERROR_PIPE_CONNECTED;
                if connected {
                    let mut data = Vec::new();
                    let mut buf = [0u8; 4096];
                    loop {
                        let mut read = 0u32;
                        if ReadFile(h, buf.as_mut_ptr(), buf.len() as u32, &mut read, null_mut()) == 0 || read == 0 {
                            break;
                        }
                        data.extend_from_slice(&buf[..read as usize]);
                    }
                    let text = String::from_utf8_lossy(&data);
                    let list: Vec<PathBuf> = text.lines().filter(|l| !l.is_empty()).map(PathBuf::from).collect();
                    on_args(list);
                }
                DisconnectNamedPipe(h);
                CloseHandle(h);
            }
        });
    }
}

impl SingleInstance {
    /// 尝试成为主实例。返回 None 表示已有实例在运行，参数已转发。
    /// on_args 在其他进程转来路径时调用（空列表表示只需要把窗口调到前台），在后台线程触发。
    pub fn try_start(name: &str, args: &[PathBuf], on_args: impl Fn(Vec<PathBuf>) + Send + 'static) -> Option<SingleInstance> {
        #[cfg(windows)]
        {
            let (mutex, created) = win::create_mutex(name);
            if !created {
                win::close(mutex);
                win::forward(name, args);
                return None;
            }
            win::listen(name, Box::new(on_args));
            Some(SingleInstance { mutex })
        }
        #[cfg(not(windows))]
        {
            let _ = (name, args, on_args);
            Some(SingleInstance {})
        }
    }
}

impl Drop for SingleInstance {
    fn drop(&mut self) {
        #[cfg(windows)]
        win::close(self.mutex);
    }
}
