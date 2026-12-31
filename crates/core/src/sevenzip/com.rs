//! 7z.dll 的 COM 接口。7-Zip 的接口是普通的 IUnknown 虚表，这里手写需要的部分：
//! 调用 7z.dll 的 IInArchive / ISetProperties，以及交给 7z.dll 的读写流和回调。

#![allow(clippy::missing_safety_doc)]

use std::ffi::c_void;
use std::fs::{self, File, OpenOptions};
use std::io::{BufReader, BufWriter, Read, Seek, SeekFrom, Write};
use std::mem::offset_of;
use std::os::windows::ffi::OsStrExt;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use std::ptr::null_mut;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::mpsc::{sync_channel, Receiver, SyncSender};
use std::sync::{Arc, Mutex};

use super::{op, ReadSeek, Sink, Source, Tuning};
use crate::models::{ArchiveResult, ResultKind, FAKE_PASSWORD};
use crate::naming::{self, Signature};

type HRESULT = i32;
const S_OK: HRESULT = 0;
const S_FALSE: HRESULT = 1;
const E_NOINTERFACE: HRESULT = 0x8000_4002u32 as i32;
const E_ABORT: HRESULT = 0x8000_4004u32 as i32;
const E_FAIL: HRESULT = 0x8000_4005u32 as i32;
const E_INVALIDARG: HRESULT = 0x8007_0057u32 as i32;

#[repr(C)]
#[derive(Clone, Copy, PartialEq, Eq)]
pub struct Guid {
    d1: u32,
    d2: u16,
    d3: u16,
    d4: [u8; 8],
}

const fn iid(group: u8, id: u8) -> Guid {
    Guid { d1: 0x2317_0F69, d2: 0x40C1, d3: 0x278A, d4: [0, 0, 0, group, 0, id, 0, 0] }
}

const fn clsid(format: u8) -> Guid {
    Guid { d1: 0x2317_0F69, d2: 0x40C1, d3: 0x278A, d4: [0x10, 0, 0, 1, 0x10, format, 0, 0] }
}

const IID_IUNKNOWN: Guid = Guid { d1: 0, d2: 0, d3: 0, d4: [0xC0, 0, 0, 0, 0, 0, 0, 0x46] };
const IID_SEQ_IN: Guid = iid(3, 0x01);
const IID_SEQ_OUT: Guid = iid(3, 0x02);
const IID_IN_STREAM: Guid = iid(3, 0x03);
const IID_PROGRESS: Guid = iid(0, 0x05);
const IID_CRYPTO_PASSWORD: Guid = iid(5, 0x10);
const IID_SET_PROPERTIES: Guid = iid(6, 0x03);
const IID_OPEN_CALLBACK: Guid = iid(6, 0x10);
const IID_EXTRACT_CALLBACK: Guid = iid(6, 0x20);
const IID_ARCHIVE_OPEN_SEQ: Guid = iid(6, 0x61);
const IID_OPEN_VOLUME_CALLBACK: Guid = iid(6, 0x30);
const IID_IN_ARCHIVE: Guid = iid(6, 0x60);

const KPID_PATH: u32 = 3;
const KPID_NAME: u32 = 4;
const KPID_IS_DIR: u32 = 6;
const KPID_SIZE: u32 = 7;
const KPID_ATTRIB: u32 = 9;
const KPID_MTIME: u32 = 12;
const KPID_ENCRYPTED: u32 = 15;
const KPID_DICTIONARY_SIZE: u32 = 18;
const KPID_METHOD: u32 = 22;
const KPID_POSIX_ATTRIB: u32 = 53;

const VT_BOOL: u16 = 11;
const VT_BSTR: u16 = 8;
const VT_UI4: u16 = 19;
const VT_UI8: u16 = 21;
const VT_FILETIME: u16 = 64;

#[repr(C)]
#[derive(Default)]
struct PropVariant {
    vt: u16,
    r1: u16,
    r2: u16,
    r3: u16,
    val: u64,
    val2: u64,
}

#[link(name = "oleaut32")]
extern "system" {
    fn SysAllocStringLen(p: *const u16, len: u32) -> *mut u16;
    fn SysStringLen(p: *const u16) -> u32;
}

#[link(name = "ole32")]
extern "system" {
    fn PropVariantClear(p: *mut PropVariant) -> HRESULT;
}

fn bstr(s: &str) -> *mut u16 {
    let w: Vec<u16> = s.encode_utf16().collect();
    unsafe { SysAllocStringLen(w.as_ptr(), w.len() as u32) }
}

fn wide(p: &Path) -> Vec<u16> {
    p.as_os_str().encode_wide().chain(std::iter::once(0)).collect()
}

pub type CreateObjectFn = unsafe extern "system" fn(*const Guid, *const Guid, *mut *mut c_void) -> HRESULT;

pub fn load(dll: &Path) -> Option<CreateObjectFn> {
    use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LoadLibraryW};
    if !dll.is_file() {
        return None;
    }
    unsafe {
        let lib = LoadLibraryW(wide(dll).as_ptr());
        if lib.is_null() {
            return None;
        }
        let f = GetProcAddress(lib, c"CreateObject".as_ptr() as *const u8)?;
        Some(std::mem::transmute::<unsafe extern "system" fn() -> isize, CreateObjectFn>(f))
    }
}

pub fn file_version(path: &Path) -> Option<String> {
    use windows_sys::Win32::Storage::FileSystem::{GetFileVersionInfoSizeW, GetFileVersionInfoW, VerQueryValueW, VS_FIXEDFILEINFO};
    let w = wide(path);
    unsafe {
        let size = GetFileVersionInfoSizeW(w.as_ptr(), null_mut());
        if size == 0 {
            return None;
        }
        let mut buf = vec![0u8; size as usize];
        if GetFileVersionInfoW(w.as_ptr(), 0, size, buf.as_mut_ptr() as *mut c_void) == 0 {
            return None;
        }
        let mut info: *mut c_void = null_mut();
        let mut len = 0u32;
        let root: Vec<u16> = "\\".encode_utf16().chain(std::iter::once(0)).collect();
        if VerQueryValueW(buf.as_ptr() as *const c_void, root.as_ptr(), &mut info, &mut len) == 0 || info.is_null() {
            return None;
        }
        let fixed = &*(info as *const VS_FIXEDFILEINFO);
        Some(format!("{}.{:02}", fixed.dwFileVersionMS >> 16, fixed.dwFileVersionMS & 0xFFFF))
    }
}

// ---------- 调用 7z.dll 的接口 ----------

#[repr(C)]
struct UnknownVtbl {
    query_interface: unsafe extern "system" fn(*mut c_void, *const Guid, *mut *mut c_void) -> HRESULT,
    add_ref: unsafe extern "system" fn(*mut c_void) -> u32,
    release: unsafe extern "system" fn(*mut c_void) -> u32,
}

#[repr(C)]
struct InArchiveVtbl {
    base: UnknownVtbl,
    open: unsafe extern "system" fn(*mut c_void, *mut c_void, *const u64, *mut c_void) -> HRESULT,
    close: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    get_number_of_items: unsafe extern "system" fn(*mut c_void, *mut u32) -> HRESULT,
    get_property: unsafe extern "system" fn(*mut c_void, u32, u32, *mut PropVariant) -> HRESULT,
    extract: unsafe extern "system" fn(*mut c_void, *const u32, u32, i32, *mut c_void) -> HRESULT,
}

#[repr(C)]
struct SetPropertiesVtbl {
    base: UnknownVtbl,
    set_properties: unsafe extern "system" fn(*mut c_void, *const *const u16, *const PropVariant, u32) -> HRESULT,
}

#[repr(C)]
struct OpenSeqVtbl {
    base: UnknownVtbl,
    open_seq: unsafe extern "system" fn(*mut c_void, *mut c_void) -> HRESULT,
}

unsafe fn vtbl<'a, T>(obj: *mut c_void) -> &'a T {
    &**(obj as *mut *const T)
}

unsafe fn release(obj: *mut c_void) {
    if !obj.is_null() {
        (vtbl::<UnknownVtbl>(obj).release)(obj);
    }
}

// ---------- 交给 7z.dll 的对象 ----------

/// 有引用计数的 COM 对象。interface 返回支持的接口指针（指向对象里对应虚表字段的地址）。
trait ComObject: Sized {
    fn refs(&self) -> &AtomicU32;
    fn interface(&self, iid: &Guid) -> Option<*mut c_void>;
}

unsafe fn base<T>(this: *mut c_void, offset: usize) -> *mut T {
    (this as *mut u8).sub(offset) as *mut T
}

unsafe extern "system" fn qi<T: ComObject, const OFF: usize>(this: *mut c_void, iid: *const Guid, out: *mut *mut c_void) -> HRESULT {
    let obj = &*base::<T>(this, OFF);
    match obj.interface(&*iid) {
        Some(p) => {
            obj.refs().fetch_add(1, Ordering::SeqCst);
            *out = p;
            S_OK
        }
        None => {
            *out = null_mut();
            E_NOINTERFACE
        }
    }
}

unsafe extern "system" fn add_ref<T: ComObject, const OFF: usize>(this: *mut c_void) -> u32 {
    (*base::<T>(this, OFF)).refs().fetch_add(1, Ordering::SeqCst) + 1
}

unsafe extern "system" fn release_obj<T: ComObject, const OFF: usize>(this: *mut c_void) -> u32 {
    let p = base::<T>(this, OFF);
    let n = (*p).refs().fetch_sub(1, Ordering::SeqCst) - 1;
    if n == 0 {
        drop(Box::from_raw(p));
    }
    n
}

const fn unknown<T: ComObject, const OFF: usize>() -> UnknownVtbl {
    UnknownVtbl { query_interface: qi::<T, OFF>, add_ref: add_ref::<T, OFF>, release: release_obj::<T, OFF> }
}

fn into_com<T>(obj: T) -> *mut T {
    Box::into_raw(Box::new(obj))
}

// ----- 读文件：IInStream -----

#[repr(C)]
struct InStreamVtbl {
    base: UnknownVtbl,
    read: unsafe extern "system" fn(*mut c_void, *mut c_void, u32, *mut u32) -> HRESULT,
    seek: unsafe extern "system" fn(*mut c_void, i64, u32, *mut u64) -> HRESULT,
}

#[repr(C)]
struct InStream {
    vtbl: *const InStreamVtbl,
    refs: AtomicU32,
    inner: Mutex<Box<dyn ReadSeek>>,
}

impl ComObject for InStream {
    fn refs(&self) -> &AtomicU32 {
        &self.refs
    }
    fn interface(&self, iid: &Guid) -> Option<*mut c_void> {
        [IID_IUNKNOWN, IID_SEQ_IN, IID_IN_STREAM].contains(iid).then_some(self as *const _ as *mut c_void)
    }
}

static IN_STREAM_VTBL: InStreamVtbl = InStreamVtbl { base: unknown::<InStream, 0>(), read: in_read, seek: in_seek };

unsafe extern "system" fn in_read(this: *mut c_void, data: *mut c_void, size: u32, processed: *mut u32) -> HRESULT {
    let s = &*(this as *mut InStream);
    let buf = std::slice::from_raw_parts_mut(data as *mut u8, size as usize);
    let mut r = s.inner.lock().unwrap();
    let mut total = 0usize;
    let mut hr = S_OK;
    while total < buf.len() {
        match r.read(&mut buf[total..]) {
            Ok(0) => break,
            Ok(n) => total += n,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(_) => {
                hr = E_FAIL;
                break;
            }
        }
    }
    if !processed.is_null() {
        *processed = total as u32;
    }
    hr
}

unsafe extern "system" fn in_seek(this: *mut c_void, offset: i64, origin: u32, new_pos: *mut u64) -> HRESULT {
    let s = &*(this as *mut InStream);
    let pos = match origin {
        0 => SeekFrom::Start(offset.max(0) as u64),
        1 => SeekFrom::Current(offset),
        2 => SeekFrom::End(offset),
        _ => return E_INVALIDARG,
    };
    if origin == 0 && offset < 0 {
        return E_INVALIDARG;
    }
    match s.inner.lock().unwrap().seek(pos) {
        Ok(p) => {
            if !new_pos.is_null() {
                *new_pos = p;
            }
            S_OK
        }
        Err(_) => E_INVALIDARG,
    }
}

fn new_in_stream(r: Box<dyn ReadSeek>) -> *mut c_void {
    into_com(InStream { vtbl: &IN_STREAM_VTBL, refs: AtomicU32::new(1), inner: Mutex::new(r) }) as *mut c_void
}

// ----- 两个解码器之间的管道：前一个写，后一个读，不经过磁盘 -----

#[repr(C)]
struct PipeOut {
    vtbl: *const OutStreamVtbl,
    refs: AtomicU32,
    tx: SyncSender<Vec<u8>>,
}

impl ComObject for PipeOut {
    fn refs(&self) -> &AtomicU32 {
        &self.refs
    }
    fn interface(&self, iid: &Guid) -> Option<*mut c_void> {
        [IID_IUNKNOWN, IID_SEQ_OUT].contains(iid).then_some(self as *const _ as *mut c_void)
    }
}

static PIPE_OUT_VTBL: OutStreamVtbl = OutStreamVtbl { base: unknown::<PipeOut, 0>(), write: pipe_write };

unsafe extern "system" fn pipe_write(this: *mut c_void, data: *const c_void, size: u32, processed: *mut u32) -> HRESULT {
    let s = &*(this as *mut PipeOut);
    let buf = std::slice::from_raw_parts(data as *const u8, size as usize).to_vec();
    // 读的一方已经放弃时返回错误，让前一个解码器停下来
    let ok = buf.is_empty() || s.tx.send(buf).is_ok();
    if !processed.is_null() {
        *processed = if ok { size } else { 0 };
    }
    if ok { S_OK } else { E_FAIL }
}

struct PipeState {
    rx: Receiver<Vec<u8>>,
    buf: Vec<u8>,
    pos: usize,
}

impl PipeState {
    /// 当前这一块读完了就等下一块；写的一方结束后返回 false。
    fn fill(&mut self) -> bool {
        while self.pos >= self.buf.len() {
            match self.rx.recv() {
                Ok(b) => {
                    self.buf = b;
                    self.pos = 0;
                }
                Err(_) => return false,
            }
        }
        true
    }

    /// 读完剩下的，返回是否全是 0（tar 末尾的填充）。
    fn drain_is_zero(&mut self) -> bool {
        let mut zero = true;
        while self.fill() {
            zero &= self.buf[self.pos..].iter().all(|&b| b == 0);
            self.pos = self.buf.len();
        }
        zero
    }
}

#[repr(C)]
struct PipeIn {
    vtbl: *const PipeInVtbl,
    refs: AtomicU32,
    state: Mutex<PipeState>,
}

#[repr(C)]
struct PipeInVtbl {
    base: UnknownVtbl,
    read: unsafe extern "system" fn(*mut c_void, *mut c_void, u32, *mut u32) -> HRESULT,
}

impl ComObject for PipeIn {
    fn refs(&self) -> &AtomicU32 {
        &self.refs
    }
    fn interface(&self, iid: &Guid) -> Option<*mut c_void> {
        [IID_IUNKNOWN, IID_SEQ_IN].contains(iid).then_some(self as *const _ as *mut c_void)
    }
}

static PIPE_IN_VTBL: PipeInVtbl = PipeInVtbl { base: unknown::<PipeIn, 0>(), read: pipe_read };

unsafe extern "system" fn pipe_read(this: *mut c_void, data: *mut c_void, size: u32, processed: *mut u32) -> HRESULT {
    let mut st = (*(this as *mut PipeIn)).state.lock().unwrap();
    let mut n = 0;
    if size > 0 && st.fill() {
        n = (st.buf.len() - st.pos).min(size as usize);
        std::ptr::copy_nonoverlapping(st.buf[st.pos..].as_ptr(), data as *mut u8, n);
        st.pos += n;
    }
    if !processed.is_null() {
        *processed = n as u32;
    }
    S_OK
}

// ----- 收尾线程：关闭文件时杀毒软件会扫描，放到别的线程，不耽误继续解压 -----

/// 写完的文件，以及要设置的修改时间和属性。
type CloseJob = (File, Option<u64>, u32);

struct Closers {
    tx: Option<SyncSender<CloseJob>>,
    threads: Vec<std::thread::JoinHandle<()>>,
}

impl Closers {
    fn new(count: usize) -> Closers {
        // 排队的不能太多，否则打开着的文件会越积越多
        let (tx, rx) = sync_channel::<CloseJob>(64);
        let rx = Arc::new(Mutex::new(rx));
        let threads = (0..count)
            .filter_map(|_| {
                let rx = rx.clone();
                let run = move || loop {
                    let job = rx.lock().unwrap().recv();
                    let Ok(job) = job else { break };
                    close_file(job);
                };
                std::thread::Builder::new().name("close".into()).spawn(run).ok()
            })
            .collect::<Vec<_>>();
        Closers { tx: (!threads.is_empty()).then_some(tx), threads }
    }
}

impl Drop for Closers {
    /// 等全部文件关闭：之后要移动文件夹，还有打开着的文件会移动失败。
    fn drop(&mut self) {
        self.tx.take();
        for t in self.threads.drain(..) {
            let _ = t.join();
        }
    }
}

fn close_file((file, mtime, attrs): CloseJob) {
    if mtime.is_some() || attrs != 0 {
        set_basic_info(&file, mtime, attrs);
    }
}

// ----- 写文件：ISequentialOutStream -----

#[repr(C)]
struct OutStreamVtbl {
    base: UnknownVtbl,
    write: unsafe extern "system" fn(*mut c_void, *const c_void, u32, *mut u32) -> HRESULT,
}

const HEAD_SIZE: usize = 512;

struct OutState {
    file: Option<BufWriter<File>>,
    /// 需要判断是不是压缩包时，留下文件开头的字节。
    head: Option<Vec<u8>>,
    error: Option<String>,
}

#[repr(C)]
struct OutStream {
    vtbl: *const OutStreamVtbl,
    refs: AtomicU32,
    state: Mutex<OutState>,
}

impl ComObject for OutStream {
    fn refs(&self) -> &AtomicU32 {
        &self.refs
    }
    fn interface(&self, iid: &Guid) -> Option<*mut c_void> {
        [IID_IUNKNOWN, IID_SEQ_OUT].contains(iid).then_some(self as *const _ as *mut c_void)
    }
}

static OUT_STREAM_VTBL: OutStreamVtbl = OutStreamVtbl { base: unknown::<OutStream, 0>(), write: out_write };

unsafe extern "system" fn out_write(this: *mut c_void, data: *const c_void, size: u32, processed: *mut u32) -> HRESULT {
    let s = &*(this as *mut OutStream);
    let buf = std::slice::from_raw_parts(data as *const u8, size as usize);
    let mut st = s.state.lock().unwrap();
    if let Some(head) = st.head.as_mut() {
        if head.len() < HEAD_SIZE {
            let keep = buf.len().min(HEAD_SIZE - head.len());
            head.extend_from_slice(&buf[..keep]);
        }
    }
    let result = match st.file.as_mut() {
        Some(f) => f.write_all(buf),
        None => Err(std::io::Error::other("文件已关闭")),
    };
    match result {
        Ok(()) => {
            if !processed.is_null() {
                *processed = size;
            }
            S_OK
        }
        Err(e) => {
            st.error.get_or_insert(e.to_string());
            if !processed.is_null() {
                *processed = 0;
            }
            E_FAIL
        }
    }
}

impl OutState {
    /// 写完后设置修改时间和属性（只读、隐藏、系统），一次系统调用，失败不影响解压结果。然后关闭文件。
    fn finish(&mut self, mtime: Option<u64>, extra_attrs: u32, closer: Option<&SyncSender<CloseJob>>) {
        let Some(mut f) = self.file.take() else { return };
        if let Err(e) = f.flush() {
            self.error.get_or_insert(e.to_string());
            return;
        }
        let Ok(file) = f.into_inner() else { return };
        let job = (file, mtime, extra_attrs);
        match closer {
            Some(tx) => {
                if let Err(e) = tx.send(job) {
                    close_file(e.0);
                }
            }
            None => close_file(job),
        }
    }

    fn close(&mut self) {
        if let Some(mut f) = self.file.take() {
            if let Err(e) = f.flush() {
                self.error.get_or_insert(e.to_string());
            }
        }
    }

    fn looks_like_archive(&self) -> bool {
        self.head.as_ref().is_some_and(|h| naming::detect(h) != Signature::None)
    }
}

/// 要设置的只读、隐藏、系统属性。带 Unix 权限的（tar 等），没有任何写权限时算只读，与 7-Zip 相同。
fn windows_attrs(a: u32) -> u32 {
    let mut r = a & 0x7;
    if a & 0x8000 != 0 && (a >> 16) & 0o222 == 0 {
        r |= 0x1;
    }
    r
}

fn set_basic_info(file: &File, mtime: Option<u64>, extra_attrs: u32) {
    use windows_sys::Win32::Storage::FileSystem::{FileBasicInfo, SetFileInformationByHandle, FILE_BASIC_INFO};
    let info = FILE_BASIC_INFO {
        CreationTime: 0,
        LastAccessTime: 0,
        LastWriteTime: mtime.unwrap_or(0) as i64,
        ChangeTime: 0,
        // 0 表示不改；要改时保留新文件默认的“存档”属性
        FileAttributes: if extra_attrs != 0 { 0x20 | extra_attrs } else { 0 },
    };
    unsafe {
        SetFileInformationByHandle(
            file.as_raw_handle() as _,
            FileBasicInfo,
            &info as *const _ as *const c_void,
            std::mem::size_of::<FILE_BASIC_INFO>() as u32,
        );
    }
}

// ----- 打开时的回调：要密码、要后面的分卷 -----

#[repr(C)]
struct OpenCallbackVtbl {
    base: UnknownVtbl,
    set_total: unsafe extern "system" fn(*mut c_void, *const u64, *const u64) -> HRESULT,
    set_completed: unsafe extern "system" fn(*mut c_void, *const u64, *const u64) -> HRESULT,
}

#[repr(C)]
struct PasswordVtbl {
    base: UnknownVtbl,
    get_password: unsafe extern "system" fn(*mut c_void, *mut *mut u16) -> HRESULT,
}

#[repr(C)]
struct VolumeVtbl {
    base: UnknownVtbl,
    get_property: unsafe extern "system" fn(*mut c_void, u32, *mut PropVariant) -> HRESULT,
    get_stream: unsafe extern "system" fn(*mut c_void, *const u16, *mut *mut c_void) -> HRESULT,
}

#[repr(C)]
struct OpenCallback {
    vtbl: *const OpenCallbackVtbl,
    pw_vtbl: *const PasswordVtbl,
    vol_vtbl: *const VolumeVtbl,
    refs: AtomicU32,
    password: Option<String>,
    first: PathBuf,
    asked: AtomicBool,
    /// 打开大文件时 7-Zip 会不断报告进度，借这个机会响应停止。
    stop: Arc<AtomicBool>,
}

impl ComObject for OpenCallback {
    fn refs(&self) -> &AtomicU32 {
        &self.refs
    }
    fn interface(&self, iid: &Guid) -> Option<*mut c_void> {
        if *iid == IID_IUNKNOWN || *iid == IID_OPEN_CALLBACK {
            Some(&self.vtbl as *const _ as *mut c_void)
        } else if *iid == IID_CRYPTO_PASSWORD {
            Some(&self.pw_vtbl as *const _ as *mut c_void)
        } else if *iid == IID_OPEN_VOLUME_CALLBACK {
            Some(&self.vol_vtbl as *const _ as *mut c_void)
        } else {
            None
        }
    }
}

const OC_PW: usize = offset_of!(OpenCallback, pw_vtbl);
const OC_VOL: usize = offset_of!(OpenCallback, vol_vtbl);

static OPEN_CB_VTBL: OpenCallbackVtbl =
    OpenCallbackVtbl { base: unknown::<OpenCallback, 0>(), set_total: open_set, set_completed: open_set };
static OPEN_PW_VTBL: PasswordVtbl = PasswordVtbl { base: unknown::<OpenCallback, OC_PW>(), get_password: open_password };
static OPEN_VOL_VTBL: VolumeVtbl =
    VolumeVtbl { base: unknown::<OpenCallback, OC_VOL>(), get_property: open_vol_property, get_stream: open_vol_stream };

unsafe extern "system" fn open_set(this: *mut c_void, _: *const u64, _: *const u64) -> HRESULT {
    let cb = &*(this as *mut OpenCallback);
    if cb.stop.load(Ordering::Relaxed) { E_ABORT } else { S_OK }
}

unsafe extern "system" fn open_password(this: *mut c_void, out: *mut *mut u16) -> HRESULT {
    let cb = &*base::<OpenCallback>(this, OC_PW);
    cb.asked.store(true, Ordering::SeqCst);
    match &cb.password {
        Some(p) => {
            *out = bstr(p);
            S_OK
        }
        None => {
            *out = null_mut();
            E_ABORT
        }
    }
}

/// 7-Zip 问首卷的文件名，用来推算后面各卷的名字。
unsafe extern "system" fn open_vol_property(this: *mut c_void, prop: u32, value: *mut PropVariant) -> HRESULT {
    let cb = &*base::<OpenCallback>(this, OC_VOL);
    if prop == KPID_NAME && !value.is_null() {
        let name = cb.first.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default();
        *value = PropVariant { vt: VT_BSTR, val: bstr(&name) as u64, ..Default::default() };
    }
    S_OK
}

unsafe extern "system" fn open_vol_stream(this: *mut c_void, name: *const u16, out: *mut *mut c_void) -> HRESULT {
    let cb = &*base::<OpenCallback>(this, OC_VOL);
    if !out.is_null() {
        *out = null_mut();
    }
    let mut len = 0;
    while *name.add(len) != 0 {
        len += 1;
    }
    let name = String::from_utf16_lossy(std::slice::from_raw_parts(name, len));
    let p = Path::new(&name);
    let path = if p.is_absolute() { p.to_path_buf() } else { cb.first.parent().unwrap_or(Path::new("")).join(p) };
    match File::open(&path) {
        Ok(f) if path.is_file() => {
            *out = new_in_stream(Box::new(BufReader::with_capacity(1 << 16, f)));
            S_OK
        }
        _ => S_FALSE,
    }
}

// ----- 解压和测试时的回调 -----

#[repr(C)]
struct ExtractCallbackVtbl {
    base: UnknownVtbl,
    set_total: unsafe extern "system" fn(*mut c_void, u64) -> HRESULT,
    set_completed: unsafe extern "system" fn(*mut c_void, *const u64) -> HRESULT,
    get_stream: unsafe extern "system" fn(*mut c_void, u32, *mut *mut c_void, i32) -> HRESULT,
    prepare_operation: unsafe extern "system" fn(*mut c_void, i32) -> HRESULT,
    set_operation_result: unsafe extern "system" fn(*mut c_void, i32) -> HRESULT,
}

/// 解压时每个条目需要的信息。
struct ExtractItem {
    path: String,
    parts: Vec<String>,
    is_dir: bool,
    attrib: Option<u32>,
    mtime: Option<u64>,
    encrypted: bool,
}

/// 写到文件夹时的状态；为空表示只测试，不写文件。
struct FolderTarget {
    root: PathBuf,
    items: Arc<Vec<ExtractItem>>,
    /// 边读边解压的 tar：事先不知道有哪些条目，解到时才读出来。
    lazy: Option<LazyItems>,
    closer: Option<SyncSender<CloseJob>>,
    /// 解压到全新的空文件夹时，磁盘上有什么完全由我们自己写入，重名判断不必再去查磁盘。
    fresh: bool,
    /// 已经建好的文件夹、已经写出的文件（小写的完整路径）。
    dirs: std::collections::HashSet<String>,
    files: std::collections::HashSet<String>,
    folder_times: Vec<(PathBuf, u64)>,
    nested: Vec<PathBuf>,
    current: Option<(*mut OutStream, PathBuf, u32, bool)>,
    io_error: Option<String>,
}

struct LazyItems {
    archive: *mut c_void,
    rules: Vec<regex::Regex>,
}

struct ExtractState {
    total: u64,
    last_percent: Option<u32>,
    result: i32,
    first_error: Option<(u32, i32)>,
    current_index: u32,
    target: Option<FolderTarget>,
    /// 只试开头时：处理到这么多字节就中断。
    limit: Option<u64>,
    limit_reached: bool,
    /// 不写文件，送进管道。
    pipe: Option<*mut PipeOut>,
}

#[repr(C)]
struct ExtractCallback {
    vtbl: *const ExtractCallbackVtbl,
    pw_vtbl: *const PasswordVtbl,
    refs: AtomicU32,
    password: String,
    stop: Arc<AtomicBool>,
    /// 几个线程一起解压时，一个出错其余的都停下来。
    abort: Option<Arc<AtomicBool>>,
    sink: Option<Arc<dyn Sink>>,
    state: Mutex<ExtractState>,
}

impl ExtractCallback {
    fn should_stop(&self) -> bool {
        self.stop.load(Ordering::Relaxed) || self.abort.as_ref().is_some_and(|a| a.load(Ordering::Relaxed))
    }

    fn set_abort(&self) {
        if let Some(a) = &self.abort {
            a.store(true, Ordering::Relaxed);
        }
    }
}

impl ComObject for ExtractCallback {
    fn refs(&self) -> &AtomicU32 {
        &self.refs
    }
    fn interface(&self, iid: &Guid) -> Option<*mut c_void> {
        if *iid == IID_IUNKNOWN || *iid == IID_EXTRACT_CALLBACK || *iid == IID_PROGRESS {
            Some(&self.vtbl as *const _ as *mut c_void)
        } else if *iid == IID_CRYPTO_PASSWORD {
            Some(&self.pw_vtbl as *const _ as *mut c_void)
        } else {
            None
        }
    }
}

const EC_PW: usize = offset_of!(ExtractCallback, pw_vtbl);

static EXTRACT_CB_VTBL: ExtractCallbackVtbl = ExtractCallbackVtbl {
    base: unknown::<ExtractCallback, 0>(),
    set_total: ex_set_total,
    set_completed: ex_set_completed,
    get_stream: ex_get_stream,
    prepare_operation: ex_prepare,
    set_operation_result: ex_set_result,
};
static EXTRACT_PW_VTBL: PasswordVtbl = PasswordVtbl { base: unknown::<ExtractCallback, EC_PW>(), get_password: ex_password };

unsafe extern "system" fn ex_password(this: *mut c_void, out: *mut *mut u16) -> HRESULT {
    let cb = &*base::<ExtractCallback>(this, EC_PW);
    *out = bstr(&cb.password);
    S_OK
}

unsafe extern "system" fn ex_set_total(this: *mut c_void, total: u64) -> HRESULT {
    let cb = &*(this as *mut ExtractCallback);
    cb.state.lock().unwrap().total = total;
    S_OK
}

unsafe extern "system" fn ex_set_completed(this: *mut c_void, value: *const u64) -> HRESULT {
    let cb = &*(this as *mut ExtractCallback);
    if !value.is_null() {
        let mut st = cb.state.lock().unwrap();
        if st.limit.is_some_and(|n| *value >= n) {
            st.limit_reached = true;
            return E_ABORT;
        }
        if st.total > 0 {
            let percent = ((*value as u128 * 100 / st.total as u128).min(100)) as u32;
            if st.last_percent != Some(percent) {
                st.last_percent = Some(percent);
                drop(st);
                if let Some(s) = &cb.sink {
                    s.extract_progress(percent);
                }
            }
        }
    }
    if cb.should_stop() { E_ABORT } else { S_OK }
}

unsafe extern "system" fn ex_prepare(_: *mut c_void, _: i32) -> HRESULT {
    S_OK
}

unsafe extern "system" fn ex_get_stream(this: *mut c_void, index: u32, out: *mut *mut c_void, mode: i32) -> HRESULT {
    let cb = &*(this as *mut ExtractCallback);
    if !out.is_null() {
        *out = null_mut();
    }
    if cb.should_stop() {
        return E_ABORT;
    }
    let mut st = cb.state.lock().unwrap();
    st.current_index = index;
    if let Some(p) = st.pipe {
        (*p).refs.fetch_add(1, Ordering::SeqCst);
        *out = p as *mut c_void;
        return S_OK;
    }
    // 只测试时不需要输出流，7-Zip 仍会完整解码并校验
    let Some(t) = st.target.as_mut() else { return S_OK };
    if !t.load_lazy(index) {
        return S_OK;
    }
    if mode != 0 || index as usize >= t.items.len() {
        return S_OK;
    }
    match t.open(index) {
        Ok(Some(stream)) => {
            *out = stream as *mut c_void;
            S_OK
        }
        Ok(None) => S_OK,
        Err(e) => {
            let path = t.items[index as usize].path.clone();
            t.io_error.get_or_insert(format!("无法写入 {path}：{e}"));
            cb.set_abort();
            E_ABORT
        }
    }
}

unsafe extern "system" fn ex_set_result(this: *mut c_void, result: i32) -> HRESULT {
    let cb = &*(this as *mut ExtractCallback);
    let mut st = cb.state.lock().unwrap();
    st.result = result;
    let index = st.current_index;
    if result != op::OK && st.first_error.is_none() {
        st.first_error = Some((index, result));
        cb.set_abort();
    }
    if let Some(t) = st.target.as_mut() {
        t.finish_current(result == op::OK);
    }
    S_OK
}

impl FolderTarget {
    fn new(root: PathBuf, items: Arc<Vec<ExtractItem>>, fresh: bool, closer: Option<SyncSender<CloseJob>>) -> FolderTarget {
        let dirs = std::iter::once(Self::key(&root)).collect();
        FolderTarget {
            root,
            items,
            lazy: None,
            closer,
            fresh,
            dirs,
            files: Default::default(),
            folder_times: Vec::new(),
            nested: Vec::new(),
            current: None,
            io_error: None,
        }
    }

    /// 边读边解压时，读出这一项的信息；按规则要跳过的返回 false。
    fn load_lazy(&mut self, index: u32) -> bool {
        let Some(lazy) = &self.lazy else { return true };
        let list = Arc::get_mut(&mut self.items).unwrap();
        while list.len() <= index as usize {
            list.push(read_item(lazy.archive, list.len() as u32, String::new()));
        }
        !super::excluded(&lazy.rules, &list[index as usize].parts)
    }

    fn key(p: &Path) -> String {
        p.to_string_lossy().to_lowercase()
    }

    /// 每个文件夹只建一次，并记下它的各级上层，之后同一文件夹里的文件不再调用系统。
    fn ensure_dir(&mut self, dir: &Path) -> std::io::Result<()> {
        if self.dirs.contains(&Self::key(dir)) {
            return Ok(());
        }
        fs::create_dir_all(dir)?;
        let root_len = self.root.as_os_str().len();
        let mut d = Some(dir);
        while let Some(x) = d {
            if x.as_os_str().len() <= root_len || !self.dirs.insert(Self::key(x)) {
                break;
            }
            d = x.parent();
        }
        Ok(())
    }

    /// 与 7z.exe -aou 相同：已有同名文件时改成 名字_1.扩展名。
    fn free_name(&self, path: &Path) -> PathBuf {
        let taken = |p: &Path| {
            let k = Self::key(p);
            self.files.contains(&k) || self.dirs.contains(&k) || crate::fileops::exists(p)
        };
        if !taken(path) {
            return path.to_path_buf();
        }
        let dir = path.parent().unwrap_or(Path::new(""));
        let name = path.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default();
        let (stem, ext) = crate::fileops::split_ext(&name);
        (1..).map(|i| dir.join(format!("{stem}_{i}{ext}"))).find(|c| !taken(c)).unwrap()
    }

    fn open(&mut self, index: u32) -> std::io::Result<Option<*mut OutStream>> {
        let item = &self.items[index as usize];
        let mut full = self.root.clone();
        for p in &item.parts {
            full.push(p);
        }
        if item.is_dir {
            let mtime = item.mtime;
            self.ensure_dir(&full)?;
            if let Some(t) = mtime {
                self.folder_times.push((full, t));
            }
            return Ok(None);
        }
        if let Some(dir) = full.parent() {
            let dir = dir.to_path_buf();
            self.ensure_dir(&dir)?;
        }
        let k = Self::key(&full);
        if !self.fresh || self.files.contains(&k) || self.dirs.contains(&k) {
            full = self.free_name(&full);
        }
        self.files.insert(Self::key(&full));
        // 递归解压用：扩展名就是压缩包的直接记下；其余的看写出的头几百字节，docx 这类一律不算
        let name = full.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default();
        let excluded = naming::is_excluded(&name);
        let by_name = !excluded && naming::is_archive_by_name(&name);
        let file = OpenOptions::new().write(true).create_new(true).open(&full)?;
        let stream = into_com(OutStream {
            vtbl: &OUT_STREAM_VTBL,
            // 一份给 7-Zip，一份自己留着，在 SetOperationResult 里收尾
            refs: AtomicU32::new(2),
            state: Mutex::new(OutState {
                file: Some(BufWriter::with_capacity(1 << 16, file)),
                head: (!excluded && !by_name).then(|| Vec::with_capacity(HEAD_SIZE)),
                error: None,
            }),
        });
        self.current = Some((stream, full, index, by_name));
        Ok(Some(stream))
    }

    fn finish_current(&mut self, ok: bool) {
        let Some((stream, path, index, by_name)) = self.current.take() else { return };
        unsafe {
            {
                let mut st = (*stream).state.lock().unwrap();
                if ok && st.error.is_none() {
                    let item = &self.items[index as usize];
                    let attrs = item.attrib.map_or(0, windows_attrs);
                    st.finish(item.mtime, attrs, self.closer.as_ref());
                    let after_video = |h: &Vec<u8>| crate::embedded::is_video(h) && crate::embedded::find_in_file(&path).is_some();
                    if by_name || st.looks_like_archive() || st.head.as_ref().is_some_and(after_video) {
                        self.nested.push(path.clone());
                    }
                } else {
                    st.close();
                }
                if let Some(e) = &st.error {
                    self.io_error.get_or_insert(format!("无法写入 {}：{e}", path.display()));
                }
            }
            release(stream as *mut c_void);
        }
    }
}

/// 读出一项的路径、时间、属性；没有名字的用 default_name。
fn read_item(archive: *mut c_void, i: u32, default_name: String) -> ExtractItem {
    // 只借用，不关闭
    let a = std::mem::ManuallyDrop::new(NativeArchive { obj: archive });
    let path = a.read_string(i, KPID_PATH).unwrap_or_default();
    let mut parts = super::safe_parts(&path);
    if parts.is_empty() {
        parts.push(if default_name.is_empty() { format!("未命名{}", i + 1) } else { default_name });
    }
    ExtractItem {
        path: parts.join("\\"),
        is_dir: a.read_bool(i, KPID_IS_DIR),
        // tar 这类只有 Unix 权限的，换成带 Unix 扩展标记的属性
        attrib: a
            .read_u64(i, KPID_ATTRIB)
            .map(|v| v as u32)
            .or_else(|| a.read_u64(i, KPID_POSIX_ATTRIB).map(|m| ((m as u32 & 0xFFFF) << 16) | 0x8000)),
        mtime: a.read_filetime(i, KPID_MTIME),
        encrypted: a.read_bool(i, KPID_ENCRYPTED),
        parts,
    }
}

fn new_extract_callback(password: &str, stop: Arc<AtomicBool>, sink: Option<Arc<dyn Sink>>, target: Option<FolderTarget>) -> *mut ExtractCallback {
    into_com(ExtractCallback {
        vtbl: &EXTRACT_CB_VTBL,
        pw_vtbl: &EXTRACT_PW_VTBL,
        refs: AtomicU32::new(1),
        password: password.to_string(),
        stop,
        abort: None,
        sink,
        state: Mutex::new(ExtractState { total: 0, last_percent: None, result: -1, first_error: None, current_index: 0, target, limit: None, limit_reached: false, pipe: None }),
    })
}

// ---------- 打开的压缩包 ----------

/// 一个打开的压缩包。不是线程安全的，同一时间只能由一个线程使用。
struct NativeArchive {
    obj: *mut c_void,
}

unsafe impl Send for NativeArchive {}

struct Entry {
    index: u32,
    is_dir: bool,
    size: Option<u64>,
    encrypted: bool,
}

enum OpenError {
    /// 打开时要了密码：文件名也加密了。带上要密码的格式。
    AskedPassword(u8),
    /// 不是这个格式，或者打不开。
    Failed,
}

impl NativeArchive {
    fn open(
        create: CreateObjectFn,
        format: u8,
        source: &Source,
        password: Option<&str>,
        code_page: Option<u32>,
        stop: &Arc<AtomicBool>,
    ) -> Result<NativeArchive, OpenError> {
        if stop.load(Ordering::Relaxed) {
            return Err(OpenError::Failed);
        }
        let mut obj: *mut c_void = null_mut();
        let hr = unsafe { create(&clsid(format), &IID_IN_ARCHIVE, &mut obj) };
        if hr != S_OK || obj.is_null() {
            return Err(OpenError::Failed);
        }
        let archive = NativeArchive { obj };
        if let Some(cp) = code_page {
            archive.set_code_page(cp);
        }
        // .001 式分卷接成一个流；.part1.rar、.z01 式分卷由 7-Zip 通过回调按名字要后面的卷
        let Ok(reader) = source.open_reader() else { return Err(OpenError::Failed) };
        let stream = new_in_stream(reader);
        let cb = into_com(OpenCallback {
            vtbl: &OPEN_CB_VTBL,
            pw_vtbl: &OPEN_PW_VTBL,
            vol_vtbl: &OPEN_VOL_VTBL,
            refs: AtomicU32::new(1),
            password: password.map(str::to_string),
            first: source.first().to_path_buf(),
            asked: AtomicBool::new(false),
            stop: stop.clone(),
        });
        let max_start: u64 = 1 << 23;
        let hr = unsafe { (vtbl::<InArchiveVtbl>(obj).open)(obj, stream, &max_start, cb as *mut c_void) };
        let asked = unsafe { (*cb).asked.load(Ordering::SeqCst) };
        unsafe {
            release(stream);
            release(cb as *mut c_void);
        }
        if hr == S_OK {
            Ok(archive)
        } else if asked {
            Err(OpenError::AskedPassword(format))
        } else {
            Err(OpenError::Failed)
        }
    }

    /// zip 文件名的代码页，与 7z.exe 的 -mcp 相同。
    fn set_code_page(&self, cp: u32) {
        let mut setter: *mut c_void = null_mut();
        unsafe {
            if (vtbl::<UnknownVtbl>(self.obj).query_interface)(self.obj, &IID_SET_PROPERTIES, &mut setter) != S_OK || setter.is_null() {
                return;
            }
            let name: Vec<u16> = "cp".encode_utf16().chain(std::iter::once(0)).collect();
            let names = [name.as_ptr()];
            let value = PropVariant { vt: VT_UI4, val: cp as u64, ..Default::default() };
            (vtbl::<SetPropertiesVtbl>(setter).set_properties)(setter, names.as_ptr(), &value, 1);
            release(setter);
        }
    }

    fn count(&self) -> u32 {
        let mut n = 0u32;
        unsafe {
            if (vtbl::<InArchiveVtbl>(self.obj).get_number_of_items)(self.obj, &mut n) != S_OK {
                return 0;
            }
        }
        n
    }

    fn prop(&self, index: u32, prop: u32) -> PropVariant {
        let mut v = PropVariant::default();
        unsafe {
            if (vtbl::<InArchiveVtbl>(self.obj).get_property)(self.obj, index, prop, &mut v) != S_OK {
                PropVariantClear(&mut v);
                return PropVariant::default();
            }
        }
        v
    }

    fn read_bool(&self, index: u32, prop: u32) -> bool {
        let mut v = self.prop(index, prop);
        let r = v.vt == VT_BOOL && (v.val & 0xFFFF) != 0;
        unsafe { PropVariantClear(&mut v) };
        r
    }

    fn read_u64(&self, index: u32, prop: u32) -> Option<u64> {
        let mut v = self.prop(index, prop);
        let r = match v.vt {
            VT_UI8 => Some(v.val),
            VT_UI4 => Some(v.val & 0xFFFF_FFFF),
            _ => None,
        };
        unsafe { PropVariantClear(&mut v) };
        r
    }

    fn read_filetime(&self, index: u32, prop: u32) -> Option<u64> {
        let mut v = self.prop(index, prop);
        let r = (v.vt == VT_FILETIME && v.val != 0).then_some(v.val);
        unsafe { PropVariantClear(&mut v) };
        r
    }

    fn read_string(&self, index: u32, prop: u32) -> Option<String> {
        let mut v = self.prop(index, prop);
        let r = if v.vt == VT_BSTR && v.val != 0 {
            unsafe {
                let p = v.val as *const u16;
                let len = SysStringLen(p) as usize;
                Some(String::from_utf16_lossy(std::slice::from_raw_parts(p, len)))
            }
        } else {
            None
        };
        unsafe { PropVariantClear(&mut v) };
        r
    }

    fn entries(&self) -> Vec<Entry> {
        (0..self.count())
            .map(|i| Entry {
                index: i,
                is_dir: self.read_bool(i, KPID_IS_DIR),
                size: self.read_u64(i, KPID_SIZE),
                encrypted: self.read_bool(i, KPID_ENCRYPTED),
            })
            .collect()
    }

    /// 解码这一项需要的字典大小；不知道时返回 None。
    fn dictionary_size(&self, index: u32) -> Option<u64> {
        if let Some(d) = self.read_u64(index, KPID_DICTIONARY_SIZE).filter(|&d| d > 0) {
            return Some(d);
        }
        self.read_string(index, KPID_METHOD).and_then(|m| super::parse_dictionary_size(&m))
    }

    fn extract_raw(&self, indices: &[u32], test: bool, cb: *mut ExtractCallback) -> HRESULT {
        unsafe { (vtbl::<InArchiveVtbl>(self.obj).extract)(self.obj, indices.as_ptr(), indices.len() as u32, test as i32, cb as *mut c_void) }
    }

    /// 用这个密码测试一个加密文件。与 7z.exe 一致：加密文件解出错就视为密码不对。
    /// limit 有值时只试开头：解到这么多字节还没出错就中断，返回成功，表示密码很可能是对的。
    fn test(&self, index: u32, password: &str, limit: Option<u64>, stop: &Arc<AtomicBool>) -> ArchiveResult {
        let cb = new_extract_callback(password, stop.clone(), None, None);
        unsafe { (*cb).state.lock().unwrap().limit = limit };
        let hr = self.extract_raw(&[index], true, cb);
        let (result, limit_reached) = unsafe {
            let st = (*cb).state.lock().unwrap();
            (st.result, st.limit_reached && st.first_error.is_none())
        };
        unsafe { release(cb as *mut c_void) };
        if stop.load(Ordering::Relaxed) {
            return ArchiveResult::fail(ResultKind::UserStopped);
        }
        if limit_reached || (hr == S_OK && result == op::OK) {
            return ArchiveResult::success(Some(password.to_string()));
        }
        if result == op::UNSUPPORTED_METHOD {
            return ArchiveResult::fail_with(ResultKind::UnknownError, "7-Zip 不支持这个压缩包的压缩或加密方式");
        }
        ArchiveResult::fail(ResultKind::WrongPassword)
    }
}

impl Drop for NativeArchive {
    fn drop(&mut self) {
        unsafe {
            (vtbl::<InArchiveVtbl>(self.obj).close)(self.obj);
            release(self.obj);
        }
    }
}

/// 依次尝试各个格式打开。要了密码说明格式对了，只是密码不对或没给，不再试别的格式。
fn open_any(
    create: CreateObjectFn,
    source: &Source,
    password: Option<&str>,
    code_page: Option<u32>,
    stop: &Arc<AtomicBool>,
) -> Result<(NativeArchive, u8), OpenError> {
    for format in super::format_candidates(source) {
        if stop.load(Ordering::Relaxed) {
            break;
        }
        match NativeArchive::open(create, format, source, password, code_page, stop) {
            Ok(a) => return Ok((a, format)),
            Err(OpenError::AskedPassword(f)) => return Err(OpenError::AskedPassword(f)),
            Err(OpenError::Failed) => {}
        }
    }
    Err(OpenError::Failed)
}

fn missing_volume_or_bad(source: &Source) -> ArchiveResult {
    let name = source.first().file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default();
    if source.files.len() == 1 && naming::is_strict_volume_name(&name) {
        ArchiveResult::fail(ResultKind::MissingVolume)
    } else {
        ArchiveResult::fail(ResultKind::WrongFiletype)
    }
}

/// 单个 zip 文件或 .zip.001 式分卷才做预检；.z01 式分卷的数据分在各卷里，交给 7z.dll。
fn zip_precheck(source: &Source, format: u8, target: u32, size: Option<u64>) -> Option<crate::zipcheck::ZipCryptoProbe> {
    if format != super::FMT_ZIP || (source.files.len() > 1 && !source.is_numbered_split()) {
        return None;
    }
    let mut r = source.open_reader().ok()?;
    crate::zipcheck::ZipCryptoProbe::read(&mut r, target, size)
}

/// 只试开头时解到多少字节为止。密码不对时，压缩过的数据几乎立刻就会解错，AES 的 zip 和 rar5 更是一开始就校验密码。
const QUICK_TEST_BYTES: u64 = 16 << 20;

/// 用来判断“只试开头”能不能分辨密码对错的密码，不可能是真的密码。
const IMPOSSIBLE_PASSWORD: &str = "BetterUnzip:0f6e1c9a-not-a-password";

/// 最小的加密文件也不小于 min_size 时，每个密码只试解开头一小段，返回第一个没出错的；不适用时返回 None。
/// 不压缩又不带密码校验的（例如仅存储的加密 7z），什么密码都能通过，试开头没有意义，也返回 None。
pub fn quick_candidate(
    create: CreateObjectFn,
    source: &Source,
    candidates: &[String],
    min_size: u64,
    stop: &Arc<AtomicBool>,
    sink: &dyn Sink,
) -> Option<String> {
    let (archive, format) = open_any(create, source, None, None, stop).ok()?;
    let entries = archive.entries();
    let target = entries.iter().filter(|e| !e.is_dir && e.encrypted).min_by_key(|e| e.size.unwrap_or(u64::MAX))?;
    if target.size? < min_size {
        return None;
    }
    let prechecked;
    let candidates = match zip_precheck(source, format, target.index, target.size) {
        Some(probe) => {
            prechecked = crate::zipcheck::rank(&probe, candidates);
            &prechecked[..]
        }
        None => {
            let r = archive.test(target.index, IMPOSSIBLE_PASSWORD, Some(QUICK_TEST_BYTES), stop);
            if r.kind != ResultKind::WrongPassword {
                return None;
            }
            candidates
        }
    };
    sink.step("找密码");
    let found = test_candidates(create, source, archive, format, target.index, candidates, Some(QUICK_TEST_BYTES), stop, sink);
    if found.is_success() { found.password } else { None }
}

pub fn find_password(create: CreateObjectFn, source: &Source, candidates: &[String], stop_arc: &Arc<AtomicBool>, sink: &dyn Sink) -> ArchiveResult {
    let stop: &AtomicBool = stop_arc;
    let parallel = super::default_parallelism();
    let progress = |done: usize, total: usize| sink.password_progress(done, total);

    let first = match open_any(create, source, None, None, stop_arc) {
        Ok((a, format)) => (a, format),
        Err(OpenError::AskedPassword(format)) => {
            // 打开时要了密码：文件名也加密了，每个密码都要重新打开一次来验证
            sink.step("找密码");
            let open_with = |pw: &str| {
                if stop.load(Ordering::Relaxed) {
                    return ArchiveResult::fail(ResultKind::UserStopped);
                }
                match NativeArchive::open(create, format, source, Some(pw), None, stop_arc) {
                    Ok(_) => ArchiveResult::success(Some(pw.to_string())),
                    Err(_) => ArchiveResult::fail(ResultKind::WrongPassword),
                }
            };
            if format == super::FMT_7Z {
                if let Some(probe) = source.key_probe() {
                    return super::search_with_keys(&probe, candidates, parallel, stop, sink, &open_with);
                }
            }
            return super::search(candidates, parallel, stop, &progress, &open_with);
        }
        Err(OpenError::Failed) if stop.load(Ordering::Relaxed) => return ArchiveResult::fail(ResultKind::UserStopped),
        Err(OpenError::Failed) => return missing_volume_or_bad(source),
    };
    let (archive, format) = first;
    let entries = archive.entries();
    let Some(target) = entries.iter().filter(|e| !e.is_dir && e.encrypted).min_by_key(|e| e.size.unwrap_or(u64::MAX)).map(|e| e.index) else {
        return ArchiveResult::success(Some(FAKE_PASSWORD.to_string()));
    };
    sink.step("找密码");
    // zip 传统加密：先只算 12 字节的加密头，排除绝大多数错误密码，剩下的才让 7z.dll 去解压验证
    let prechecked;
    let candidates = match zip_precheck(source, format, target, entries.iter().find(|e| e.index == target).and_then(|e| e.size)) {
        Some(probe) => {
            prechecked = crate::zipcheck::filter(&probe, candidates);
            &prechecked[..]
        }
        None => candidates,
    };
    test_candidates(create, source, archive, format, target, candidates, None, stop_arc, sink)
}

/// 拿第 target 项并行测试密码，返回按优先级第一个正确的。limit 的含义见 NativeArchive::test。
#[allow(clippy::too_many_arguments)]
fn test_candidates(
    create: CreateObjectFn,
    source: &Source,
    archive: NativeArchive,
    format: u8,
    target: u32,
    candidates: &[String],
    limit: Option<u64>,
    stop_arc: &Arc<AtomicBool>,
    sink: &dyn Sink,
) -> ArchiveResult {
    let stop: &AtomicBool = stop_arc;
    let progress = |done: usize, total: usize| sink.password_progress(done, total);
    // 字典很大时少开几个解码器，避免内存暴涨
    let parallel = super::default_parallelism().min(super::memory_limited_parallelism(archive.dictionary_size(target)));
    // 同一个打开的压缩包不能多线程同时用：每个并行任务取一个，不够再打开新的
    let pool: Mutex<Vec<NativeArchive>> = Mutex::new(vec![archive]);
    let test_with = |pw: &str| {
        if stop.load(Ordering::Relaxed) {
            return ArchiveResult::fail(ResultKind::UserStopped);
        }
        let a = pool.lock().unwrap().pop();
        let a = match a {
            Some(a) => a,
            None => match NativeArchive::open(create, format, source, None, None, stop_arc) {
                Ok(a) => a,
                Err(_) if stop.load(Ordering::Relaxed) => return ArchiveResult::fail(ResultKind::UserStopped),
                Err(_) => return ArchiveResult::fail_with(ResultKind::UnknownError, "压缩包无法再次打开"),
            },
        };
        let r = a.test(target, pw, limit, stop_arc);
        pool.lock().unwrap().push(a);
        r
    };
    if format == super::FMT_7Z {
        if let Some(probe) = source.key_probe() {
            return super::search_with_keys(&probe, candidates, parallel, stop, sink, &test_with);
        }
    }
    super::search(candidates, parallel, stop, &progress, &test_with)
}

/// 一个线程解压完的结果。
struct PartResult {
    hr: HRESULT,
    first_error: Option<(u32, i32)>,
    io_error: Option<String>,
    folder_times: Vec<(PathBuf, u64)>,
    nested: Vec<PathBuf>,
}

/// 解压 indices 里的条目到 target。
fn extract_part(archive: &NativeArchive, indices: &[u32], cb: *mut ExtractCallback) -> PartResult {
    let hr = archive.extract_raw(indices, false, cb);
    take_result(hr, cb).0
}

/// 从回调里取出结果，并释放回调。
fn take_result(hr: HRESULT, cb: *mut ExtractCallback) -> (PartResult, Arc<Vec<ExtractItem>>) {
    unsafe {
        let (mut t, first_error) = {
            let mut st = (*cb).state.lock().unwrap();
            let mut t = st.target.take().unwrap();
            t.finish_current(false);
            (t, st.first_error)
        };
        release(cb as *mut c_void);
        let part = PartResult {
            hr,
            first_error,
            io_error: t.io_error.take(),
            folder_times: std::mem::take(&mut t.folder_times),
            nested: std::mem::take(&mut t.nested),
        };
        (part, t.items.clone())
    }
}

fn apply_folder_times(list: &[(PathBuf, u64)]) {
    for (dir, t) in list {
        // FILE_FLAG_BACKUP_SEMANTICS 才能打开文件夹；FILE_WRITE_ATTRIBUTES 足够改时间
        if let Ok(f) = OpenOptions::new().access_mode(0x100).custom_flags(0x0200_0000).open(dir) {
            set_basic_info(&f, Some(*t), 0);
        }
    }
}

/// 几个线程一起解压时，把各自的进度按大小合成总进度。
struct PartSink {
    parent: Arc<dyn Sink>,
    shared: Arc<PartProgress>,
    index: usize,
}

struct PartProgress {
    percents: Vec<AtomicU32>,
    weights: Vec<u64>,
    last: AtomicU32,
}

impl Sink for PartSink {
    fn extract_progress(&self, percent: u32) {
        let p = &self.shared;
        p.percents[self.index].store(percent, Ordering::Relaxed);
        let done: u128 = p.percents.iter().zip(&p.weights).map(|(a, w)| a.load(Ordering::Relaxed) as u128 * *w as u128).sum();
        let total: u128 = p.weights.iter().map(|w| *w as u128).sum();
        let percent = (done / total.max(1)) as u32;
        if percent > p.last.fetch_max(percent, Ordering::Relaxed) {
            self.parent.extract_progress(percent);
        }
    }
}

/// 至少有这么多数据或文件时，多线程才划算。
const PARALLEL_MIN_BYTES: u64 = 32 << 20;
const PARALLEL_MIN_FILES: usize = 200;
/// 文件多到这个数才开收尾线程。
const CLOSERS_MIN_FILES: usize = 64;

/// zip 里每个文件单独压缩，可以分给几个线程同时解。返回每个线程的条目和总大小；不适合时只有一组。
fn split_work(format: u8, archive: &NativeArchive, items: &[ExtractItem], indices: &[u32], root: &Path, fresh: bool, tuning: &Tuning) -> Vec<(Vec<u32>, u64)> {
    let size = |i: u32| archive.read_u64(i, KPID_SIZE).unwrap_or(0);
    let single = || vec![(indices.to_vec(), 1)];
    if format != super::FMT_ZIP || !fresh || tuning.zip_threads == Some(1) {
        return single();
    }
    let files: Vec<(u32, u64)> = indices.iter().filter(|&&i| !items[i as usize].is_dir).map(|&i| (i, size(i))).collect();
    let bytes: u64 = files.iter().map(|f| f.1).sum();
    if files.len() < 2 || (bytes < PARALLEL_MIN_BYTES && files.len() < PARALLEL_MIN_FILES) {
        return single();
    }
    let threads = tuning.zip_threads.unwrap_or_else(|| {
        // 只有确定是固态硬盘才多线程，机械硬盘同时读写几处会更慢
        let ssd = crate::disk::disk_of(root).is_some_and(|d| d.seek_penalty == Some(false));
        if ssd { super::default_parallelism() } else { 1 }
    });
    let dictionary = files.iter().max_by_key(|f| f.1).and_then(|f| archive.dictionary_size(f.0));
    let threads = threads.min(files.len()).min(super::memory_limited_parallelism(dictionary));
    if threads < 2 {
        return single();
    }
    // 重名的要按顺序编号，几个线程各写各的会冲突，只能单线程
    let mut names = std::collections::HashSet::new();
    let mut dirs = std::collections::HashSet::new();
    for &i in indices {
        let item = &items[i as usize];
        let lower: Vec<String> = item.parts.iter().map(|p| p.to_lowercase()).collect();
        let depth = if item.is_dir { lower.len() } else { lower.len() - 1 };
        (1..=depth).for_each(|n| { dirs.insert(lower[..n].join("\\")); });
        if !item.is_dir && !names.insert(lower.join("\\")) {
            return single();
        }
    }
    if names.iter().any(|n| dirs.contains(n)) {
        return single();
    }
    // 从大到小，每次给目前最少的一组；每个文件另算一点固定开销
    let mut groups: Vec<(Vec<u32>, u64)> = vec![(Vec::new(), 1); threads];
    let mut files = files;
    files.sort_by_key(|f| std::cmp::Reverse(f.1));
    for (i, n) in files {
        let g = groups.iter_mut().min_by_key(|g| g.1).unwrap();
        g.0.push(i);
        g.1 += n + (64 << 10);
    }
    groups[0].0.extend(indices.iter().filter(|&&i| items[i as usize].is_dir));
    groups.iter_mut().for_each(|g| g.0.sort_unstable());
    groups
}

#[allow(clippy::too_many_arguments)]
pub fn extract(
    create: CreateObjectFn,
    source: &Source,
    password: &str,
    out_dir: &Path,
    exclude_rules: &[String],
    code_page: Option<u32>,
    stop: Arc<AtomicBool>,
    sink: Arc<dyn Sink>,
    tuning: &Tuning,
) -> (ArchiveResult, Vec<PathBuf>) {
    let pw = (password != FAKE_PASSWORD).then_some(password);
    let (archive, format) = match open_any(create, source, Some(pw.unwrap_or("")), code_page, &stop) {
        Ok(a) => a,
        _ if stop.load(Ordering::Relaxed) => return (ArchiveResult::fail(ResultKind::UserStopped), Vec::new()),
        Err(OpenError::AskedPassword(_)) => return (ArchiveResult::fail(ResultKind::WrongPassword), Vec::new()),
        Err(OpenError::Failed) => return (missing_volume_or_bad(source), Vec::new()),
    };
    let fresh = !out_dir.exists() || fs::read_dir(out_dir).map(|mut d| d.next().is_none()).unwrap_or(false);
    if let Err(e) = fs::create_dir_all(out_dir) {
        return (ArchiveResult::fail_with(ResultKind::UnknownError, format!("无法创建文件夹：{e}")), Vec::new());
    }
    let root = crate::fileops::full_path(out_dir);
    let rules = super::compile_rules(exclude_rules);
    let count = archive.count();
    let default_name = if count == 1 { source.default_item_name() } else { String::new() };
    let items: Vec<ExtractItem> = (0..count).map(|i| read_item(archive.obj, i, default_name.clone())).collect();
    let indices: Vec<u32> = (0..count).filter(|&i| !super::excluded(&rules, &items[i as usize].parts)).collect();
    if indices.is_empty() {
        return (ArchiveResult::success(Some(password.to_string())), Vec::new());
    }
    // 空间不够就不用开始了，免得解压很久之后才失败
    let need = indices.iter().filter_map(|&i| archive.read_u64(i, KPID_SIZE)).fold(0u64, u64::saturating_add);
    if let Some(free) = crate::disk::free_space(&root).filter(|&free| free < need) {
        let detail = format!("需要 {}，剩余 {}", crate::disk::size_text(need), crate::disk::size_text(free));
        return (ArchiveResult::fail_with(ResultKind::NotEnoughSpace, detail), Vec::new());
    }

    let groups = split_work(format, &archive, &items, &indices, &root, fresh, tuning);
    let items = Arc::new(items);
    let closers = Closers::new(if indices.len() >= CLOSERS_MIN_FILES { tuning.closers } else { 0 });
    let new_target = || FolderTarget::new(root.clone(), items.clone(), fresh, closers.tx.clone());
    let parts: Vec<PartResult> = if groups.len() == 1 {
        let cb = new_extract_callback(password, stop.clone(), Some(sink), Some(new_target()));
        vec![extract_part(&archive, &groups[0].0, cb)]
    } else {
        let abort = Arc::new(AtomicBool::new(false));
        let shared = Arc::new(PartProgress {
            percents: groups.iter().map(|_| AtomicU32::new(0)).collect(),
            weights: groups.iter().map(|g| g.1).collect(),
            last: AtomicU32::new(0),
        });
        // 同一个打开的压缩包不能多线程同时用：第一个线程用已经打开的，其余各自再打开一次
        let mut opened = Some(archive);
        std::thread::scope(|scope| {
            let threads: Vec<_> = groups
                .iter()
                .enumerate()
                .map(|(index, (list, _))| {
                    let (first, abort, stop) = (opened.take(), abort.clone(), stop.clone());
                    let sink: Arc<dyn Sink> = Arc::new(PartSink { parent: sink.clone(), shared: shared.clone(), index });
                    let target = SendTarget(new_target());
                    scope.spawn(move || {
                        let target = target.into_inner();
                        let archive = match first {
                            Some(a) => Ok(a),
                            None => NativeArchive::open(create, format, source, Some(pw.unwrap_or("")), code_page, &stop),
                        };
                        let Ok(archive) = archive else {
                            abort.store(true, Ordering::Relaxed);
                            return PartResult {
                                hr: E_FAIL,
                                first_error: None,
                                io_error: Some("压缩包无法再次打开".into()),
                                folder_times: Vec::new(),
                                nested: Vec::new(),
                            };
                        };
                        let cb = new_extract_callback(password, stop, Some(sink), Some(target));
                        unsafe { (*cb).abort = Some(abort) };
                        extract_part(&archive, list, cb)
                    })
                })
                .collect();
            threads.into_iter().map(|t| t.join().expect("解压线程意外退出")).collect()
        })
    };
    // 先等文件全部关闭，再改文件夹的时间
    drop(closers);
    parts.iter().for_each(|p| apply_folder_times(&p.folder_times));
    let mut nested: Vec<PathBuf> = parts.iter().flat_map(|p| p.nested.clone()).collect();
    if parts.len() > 1 {
        nested.sort_by(|a, b| naming::natural_path_cmp(a, b));
    }
    (combine(&parts, &items, password, &stop), nested)
}

/// 各部分的结果合成一个：出错的优先于被连带中断的。
fn combine(parts: &[PartResult], items: &[ExtractItem], password: &str, stop: &AtomicBool) -> ArchiveResult {
    if stop.load(Ordering::Relaxed) {
        ArchiveResult::fail(ResultKind::UserStopped)
    } else if let Some(io) = parts.iter().find_map(|p| p.io_error.clone()) {
        ArchiveResult::fail_with(ResultKind::UnknownError, io)
    } else if let Some((index, code)) = parts.iter().find_map(|p| p.first_error) {
        let item = &items[index as usize];
        super::map_error(code, item.encrypted, &item.path)
    } else if parts.iter().any(|p| p.hr == E_ABORT) {
        ArchiveResult::fail(ResultKind::UserStopped)
    } else if let Some(p) = parts.iter().find(|p| p.hr != S_OK) {
        ArchiveResult::fail_with(ResultKind::UnknownError, format!("7z.dll 返回 0x{:08X}", p.hr as u32))
    } else {
        ArchiveResult::success(Some(password.to_string()))
    }
}

/// 还没开始用的 FolderTarget 里没有别的线程的指针，可以交给另一个线程。
struct SendTarget(FolderTarget);
unsafe impl Send for SendTarget {}

impl SendTarget {
    fn into_inner(self) -> FolderTarget {
        self.0
    }
}

/// tar.gz 这类：一边解出 tar 一边解压里面的文件，不先把 tar 写到磁盘。
/// 里面不是 tar、数据有问题，或系统不支持时返回 None，由调用方清理后按两步来。
#[allow(clippy::too_many_arguments)]
pub fn extract_tar_stream(
    create: CreateObjectFn,
    source: &Source,
    out_dir: &Path,
    exclude_rules: &[String],
    stop: Arc<AtomicBool>,
    sink: Arc<dyn Sink>,
    tuning: &Tuning,
) -> Option<(ArchiveResult, Vec<PathBuf>)> {
    let (outer, format) = open_any(create, source, None, None, &stop).ok()?;
    if ![super::FMT_GZIP, super::FMT_XZ, super::FMT_BZIP2, super::FMT_ZSTD].contains(&format) || outer.count() != 1 {
        return None;
    }
    let rules = super::compile_rules(exclude_rules);
    // 规则要跳过里面的 tar 本身，按原来的方式处理
    if super::excluded(&rules, &read_item(outer.obj, 0, source.default_item_name()).parts) {
        return None;
    }
    fs::create_dir_all(out_dir).ok()?;
    let root = crate::fileops::full_path(out_dir);

    let mut obj: *mut c_void = null_mut();
    if unsafe { create(&clsid(super::FMT_TAR), &IID_IN_ARCHIVE, &mut obj) } != S_OK || obj.is_null() {
        return None;
    }
    let tar = NativeArchive { obj };
    let mut opener: *mut c_void = null_mut();
    if unsafe { (vtbl::<UnknownVtbl>(tar.obj).query_interface)(tar.obj, &IID_ARCHIVE_OPEN_SEQ, &mut opener) } != S_OK || opener.is_null() {
        return None;
    }

    let (tx, rx) = sync_channel::<Vec<u8>>(16);
    let failed = Arc::new(AtomicBool::new(false));
    let closers = Closers::new(tuning.closers);
    let result = std::thread::scope(|scope| {
        let (stop2, failed2) = (stop.clone(), failed.clone());
        let outer_thread = scope.spawn(move || {
            let outer = outer;
            let pipe = into_com(PipeOut { vtbl: &PIPE_OUT_VTBL, refs: AtomicU32::new(1), tx });
            let cb = new_extract_callback("", stop2, Some(sink), None);
            unsafe {
                (*cb).abort = Some(failed2);
                (*cb).state.lock().unwrap().pipe = Some(pipe);
                let hr = outer.extract_raw(&[0], false, cb);
                let ok = {
                    let st = (*cb).state.lock().unwrap();
                    hr == S_OK && st.result == op::OK && st.first_error.is_none()
                };
                release(cb as *mut c_void);
                release(pipe as *mut c_void);
                ok
            }
        });
        let stream = into_com(PipeIn {
            vtbl: &PIPE_IN_VTBL,
            refs: AtomicU32::new(1),
            state: Mutex::new(PipeState { rx, buf: Vec::new(), pos: 0 }),
        });
        let mut hr = unsafe { (vtbl::<OpenSeqVtbl>(opener).open_seq)(opener, stream as *mut c_void) };
        unsafe { release(opener) };
        let mut target = FolderTarget::new(root, Arc::new(Vec::new()), true, closers.tx.clone());
        target.lazy = Some(LazyItems { archive: tar.obj, rules });
        let cb = new_extract_callback("", stop.clone(), None, Some(target));
        if hr == S_OK {
            // 边读边解压时用空列表加 -1 表示全部
            hr = unsafe { (vtbl::<InArchiveVtbl>(tar.obj).extract)(tar.obj, std::ptr::null(), u32::MAX, 0, cb as *mut c_void) };
        }
        let (part, items) = take_result(hr, cb);
        let good = part.hr == S_OK && part.first_error.is_none() && part.io_error.is_none() && !items.is_empty();
        // tar 结束后应只剩填充的 0；读完它，外层才能校验完
        let clean = good && !stop.load(Ordering::Relaxed) && unsafe { (*stream).state.lock().unwrap().drain_is_zero() };
        if !clean {
            failed.store(true, Ordering::Relaxed);
        }
        drop(tar);
        // 释放后读的一端关闭，外层如果还在写会立刻停下来
        unsafe { release(stream as *mut c_void) };
        let outer_ok = outer_thread.join().unwrap_or(false);
        (clean && outer_ok).then_some(part)
    });
    drop(closers);
    if stop.load(Ordering::Relaxed) {
        return Some((ArchiveResult::fail(ResultKind::UserStopped), Vec::new()));
    }
    let part = result?;
    apply_folder_times(&part.folder_times);
    Some((ArchiveResult::success(Some(FAKE_PASSWORD.to_string())), part.nested))
}
