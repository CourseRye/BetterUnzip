//! 系统托盘图标：左键单击显示主窗口，右键弹出菜单（显示主窗口、退出）。
//! 只在 Windows 上有效；其他系统上 `Tray::new` 返回 None。

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[cfg_attr(not(windows), allow(dead_code))]
pub enum TrayAction {
    Show,
    Exit,
}

#[cfg(windows)]
pub use imp::Tray;

#[cfg(not(windows))]
pub struct Tray;

#[cfg(not(windows))]
impl Tray {
    pub fn new(_tooltip: &str, _on_action: impl Fn(TrayAction) + 'static) -> Option<Tray> {
        None
    }
}

#[cfg(windows)]
mod imp {
    use std::cell::{Cell, RefCell};
    use std::ptr::null;

    use windows_sys::Win32::Foundation::{HWND, LPARAM, LRESULT, POINT, WPARAM};
    use windows_sys::Win32::System::LibraryLoader::{GetModuleFileNameW, GetModuleHandleW};
    use windows_sys::Win32::UI::Shell::{
        ExtractIconExW, Shell_NotifyIconW, NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NOTIFYICONDATAW,
    };
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        AppendMenuW, CreatePopupMenu, CreateWindowExW, DefWindowProcW, DestroyIcon, DestroyMenu, DestroyWindow,
        GetCursorPos, LoadIconW, PostMessageW, RegisterClassW, RegisterWindowMessageW, SetForegroundWindow,
        TrackPopupMenu, HICON, IDI_APPLICATION, MF_SEPARATOR, MF_STRING, TPM_BOTTOMALIGN, TPM_RIGHTBUTTON, WM_APP,
        WM_COMMAND, WM_LBUTTONUP, WM_NULL, WM_RBUTTONUP, WNDCLASSW, WS_OVERLAPPED,
    };

    use super::TrayAction;

    /// 托盘图标发给窗口的消息。
    const WM_TRAY: u32 = WM_APP + 1;
    /// 菜单命令；自动化测试也可以直接向托盘窗口发送 WM_COMMAND。
    const ID_SHOW: usize = 1;
    const ID_EXIT: usize = 2;
    const CLASS_NAME: &str = "BetterUnzipTray";

    type Handler = Box<dyn Fn(TrayAction)>;

    thread_local! {
        static HANDLER: RefCell<Option<Handler>> = RefCell::new(None);
        static TASKBAR_CREATED: Cell<u32> = const { Cell::new(0) };
        static DATA: RefCell<Option<NOTIFYICONDATAW>> = const { RefCell::new(None) };
    }

    pub struct Tray {
        hwnd: HWND,
        icon: HICON,
        owns_icon: bool,
    }

    fn wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    /// 在主线程的消息循环之后执行，避免在窗口过程里直接改界面。
    fn dispatch(action: TrayAction) {
        let _ = slint::invoke_from_event_loop(move || {
            HANDLER.with(|h| {
                if let Some(f) = h.borrow().as_ref() {
                    f(action)
                }
            })
        });
    }

    unsafe fn show_menu(hwnd: HWND) {
        let menu = CreatePopupMenu();
        if menu.is_null() {
            return;
        }
        AppendMenuW(menu, MF_STRING, ID_SHOW, wide("显示主窗口").as_ptr());
        AppendMenuW(menu, MF_SEPARATOR, 0, null());
        AppendMenuW(menu, MF_STRING, ID_EXIT, wide("退出").as_ptr());
        let mut pt = POINT { x: 0, y: 0 };
        GetCursorPos(&mut pt);
        // 先把托盘窗口设为前台，点菜单外的地方菜单才会消失
        SetForegroundWindow(hwnd);
        TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, pt.x, pt.y, 0, hwnd, null());
        PostMessageW(hwnd, WM_NULL, 0, 0);
        DestroyMenu(menu);
    }

    unsafe extern "system" fn wnd_proc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
        match msg {
            WM_TRAY => {
                match lparam as u32 {
                    WM_LBUTTONUP => dispatch(TrayAction::Show),
                    WM_RBUTTONUP => show_menu(hwnd),
                    _ => {}
                }
                0
            }
            WM_COMMAND => {
                match wparam & 0xFFFF {
                    ID_SHOW => dispatch(TrayAction::Show),
                    ID_EXIT => dispatch(TrayAction::Exit),
                    _ => {}
                }
                0
            }
            // 资源管理器重启后任务栏重建，需要重新添加图标
            m if m != 0 && m == TASKBAR_CREATED.with(Cell::get) => {
                DATA.with(|d| {
                    if let Some(data) = d.borrow().as_ref() {
                        Shell_NotifyIconW(NIM_ADD, data);
                    }
                });
                0
            }
            _ => DefWindowProcW(hwnd, msg, wparam, lparam),
        }
    }

    /// 用 exe 自带的图标；取不到时用系统默认图标。
    unsafe fn load_icon() -> (HICON, bool) {
        let mut path = [0u16; 32768];
        let n = GetModuleFileNameW(std::ptr::null_mut(), path.as_mut_ptr(), path.len() as u32);
        if n > 0 {
            let mut small: HICON = std::ptr::null_mut();
            if ExtractIconExW(path.as_ptr(), 0, std::ptr::null_mut(), &mut small, 1) > 0 && !small.is_null() {
                return (small, true);
            }
        }
        (LoadIconW(std::ptr::null_mut(), IDI_APPLICATION), false)
    }

    impl Tray {
        /// 添加托盘图标。必须在主线程（界面线程）调用，`on_action` 也在主线程执行。
        pub fn new(tooltip: &str, on_action: impl Fn(TrayAction) + 'static) -> Option<Tray> {
            unsafe {
                let instance = GetModuleHandleW(null());
                let class = wide(CLASS_NAME);
                let wc = WNDCLASSW {
                    lpfnWndProc: Some(wnd_proc),
                    hInstance: instance,
                    lpszClassName: class.as_ptr(),
                    ..std::mem::zeroed()
                };
                RegisterClassW(&wc);
                TASKBAR_CREATED.with(|c| c.set(RegisterWindowMessageW(wide("TaskbarCreated").as_ptr())));
                // 普通的隐藏窗口（不是 message-only），才能收到 TaskbarCreated 广播
                let hwnd = CreateWindowExW(
                    0,
                    class.as_ptr(),
                    class.as_ptr(),
                    WS_OVERLAPPED,
                    0,
                    0,
                    0,
                    0,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    instance,
                    null(),
                );
                if hwnd.is_null() {
                    return None;
                }
                let (icon, owns_icon) = load_icon();
                let mut data: NOTIFYICONDATAW = std::mem::zeroed();
                data.cbSize = std::mem::size_of::<NOTIFYICONDATAW>() as u32;
                data.hWnd = hwnd;
                data.uID = 1;
                data.uFlags = NIF_ICON | NIF_MESSAGE | NIF_TIP;
                data.uCallbackMessage = WM_TRAY;
                data.hIcon = icon;
                for (dst, src) in data.szTip.iter_mut().zip(tooltip.encode_utf16().take(127)) {
                    *dst = src;
                }
                HANDLER.with(|h| *h.borrow_mut() = Some(Box::new(on_action)));
                // 任务栏还没准备好时添加会失败，之后收到 TaskbarCreated 会再加一次
                Shell_NotifyIconW(NIM_ADD, &data);
                DATA.with(|d| *d.borrow_mut() = Some(data));
                Some(Tray { hwnd, icon, owns_icon })
            }
        }
    }

    impl Drop for Tray {
        fn drop(&mut self) {
            unsafe {
                DATA.with(|d| {
                    if let Some(data) = d.borrow_mut().take() {
                        Shell_NotifyIconW(NIM_DELETE, &data);
                    }
                });
                HANDLER.with(|h| h.borrow_mut().take());
                DestroyWindow(self.hwnd);
                if self.owns_icon {
                    DestroyIcon(self.icon);
                }
            }
        }
    }
}
