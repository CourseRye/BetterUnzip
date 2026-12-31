//! 磁盘的情况：剩余空间，以及两个位置能不能同时读写。
//! 机械硬盘同时处理两个文件时磁头来回跑，总时间反而更长；固态硬盘没有这个问题，不同的硬盘之间也互不影响。

/// 一个位置所在的物理硬盘。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Disk {
    /// 硬盘编号，跨盘卷有多个。同一块硬盘的不同分区编号相同。
    pub numbers: Vec<u32>,
    /// 有没有寻道延迟：有的是机械硬盘。查不到时为 None。
    pub seek_penalty: Option<bool>,
}

/// 两个位置能不能同时处理。拿不准时（网络位置、不回报类型的移动硬盘）按不能处理。
pub fn can_run_together(a: &Option<Disk>, b: &Option<Disk>) -> bool {
    let (Some(a), Some(b)) = (a, b) else { return false };
    let shared = a.numbers.iter().any(|n| b.numbers.contains(n));
    !shared || (a.seek_penalty == Some(false) && b.seek_penalty == Some(false))
}

/// 例如 "12.3 GB"。
pub fn size_text(bytes: u64) -> String {
    let gb = bytes as f64 / (1u64 << 30) as f64;
    if gb >= 1.0 { format!("{gb:.1} GB") } else { format!("{:.0} MB", (bytes as f64 / (1u64 << 20) as f64).ceil()) }
}

#[cfg(not(windows))]
pub fn disk_of(_: &std::path::Path) -> Option<Disk> {
    None
}

#[cfg(not(windows))]
pub fn free_space(_: &std::path::Path) -> Option<u64> {
    None
}

#[cfg(windows)]
pub use win::{disk_of, free_space};

#[cfg(windows)]
mod win {
    use std::ffi::c_void;
    use std::fs::OpenOptions;
    use std::os::windows::ffi::OsStrExt;
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
    use std::os::windows::io::AsRawHandle;
    use std::path::Path;
    use std::ptr::null_mut;

    use windows_sys::Win32::Storage::FileSystem::{GetDiskFreeSpaceExW, GetVolumeNameForVolumeMountPointW, GetVolumePathNameW};
    use windows_sys::Win32::System::IO::DeviceIoControl;

    use super::Disk;

    const IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS: u32 = 0x0056_0000;
    const IOCTL_STORAGE_QUERY_PROPERTY: u32 = 0x002D_1400;
    /// StorageDeviceSeekPenaltyProperty
    const SEEK_PENALTY_PROPERTY: u32 = 7;
    const FILE_ATTRIBUTE_COMPRESSED: u32 = 0x800;

    fn wide(s: &std::ffi::OsStr) -> Vec<u16> {
        s.encode_wide().chain(std::iter::once(0)).collect()
    }

    fn ioctl(file: &std::fs::File, code: u32, input: &[u32], out: &mut [u64]) -> Option<usize> {
        let mut got = 0u32;
        let ok = unsafe {
            DeviceIoControl(
                file.as_raw_handle() as _,
                code,
                if input.is_empty() { std::ptr::null() } else { input.as_ptr() as *const c_void },
                std::mem::size_of_val(input) as u32,
                out.as_mut_ptr() as *mut c_void,
                std::mem::size_of_val(out) as u32,
                &mut got,
                null_mut(),
            )
        };
        (ok != 0).then_some(got as usize)
    }

    /// 查询所在的物理硬盘，不需要管理员权限。网络位置等查不到时返回 None。
    pub fn disk_of(path: &Path) -> Option<Disk> {
        let full = wide(crate::fileops::full_path(path).as_os_str());
        let mut root = [0u16; 1024];
        let mut volume = [0u16; 64];
        unsafe {
            if GetVolumePathNameW(full.as_ptr(), root.as_mut_ptr(), root.len() as u32) == 0
                || GetVolumeNameForVolumeMountPointW(root.as_ptr(), volume.as_mut_ptr(), volume.len() as u32) == 0
            {
                return None;
            }
        }
        // \\?\Volume{…}\ 去掉末尾的斜杠才是卷本身
        let end = volume.iter().position(|&c| c == 0)?;
        let name = String::from_utf16_lossy(&volume[..end]);
        // 只查询属性，不要读写权限
        let file = OpenOptions::new().access_mode(0).share_mode(3).open(name.trim_end_matches('\\')).ok()?;

        // VOLUME_DISK_EXTENTS：数量（8 字节对齐），然后每项 24 字节，开头是硬盘编号
        let mut extents = [0u64; 1 + 3 * 32];
        ioctl(&file, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, &[], &mut extents)?;
        let count = (extents[0] as u32 as usize).min(32);
        let numbers: Vec<u32> = (0..count).map(|i| extents[1 + i * 3] as u32).collect();
        if numbers.is_empty() {
            return None;
        }
        // DEVICE_SEEK_PENALTY_DESCRIPTOR：版本、大小、有没有寻道延迟（第 9 个字节）
        let mut desc = [0u64; 2];
        let seek_penalty = ioctl(&file, IOCTL_STORAGE_QUERY_PROPERTY, &[SEEK_PENALTY_PROPERTY, 0, 0], &mut desc)
            .filter(|n| *n >= 9)
            .map(|_| desc[1] & 0xFF != 0);
        Some(Disk { numbers, seek_penalty })
    }

    /// 这个文件夹还能写入多少字节；开了 NTFS 压缩的文件夹算不准，返回 None。
    pub fn free_space(dir: &Path) -> Option<u64> {
        if std::fs::metadata(dir).ok()?.file_attributes() & FILE_ATTRIBUTE_COMPRESSED != 0 {
            return None;
        }
        let mut free = 0u64;
        let ok = unsafe { GetDiskFreeSpaceExW(wide(dir.as_os_str()).as_ptr(), &mut free, null_mut(), null_mut()) };
        (ok != 0).then_some(free)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn together() {
        let d = |n: &[u32], s| Some(Disk { numbers: n.to_vec(), seek_penalty: s });
        assert!(can_run_together(&d(&[0], Some(false)), &d(&[0], Some(false))), "同一块固态");
        assert!(!can_run_together(&d(&[0], Some(true)), &d(&[0], Some(true))), "同一块机械");
        assert!(!can_run_together(&d(&[0], None), &d(&[0], None)), "查不到类型");
        assert!(can_run_together(&d(&[0], Some(true)), &d(&[1], None)), "两块不同的硬盘");
        assert!(!can_run_together(&d(&[0, 1], Some(true)), &d(&[1], Some(true))), "跨盘卷与其中一块");
        assert!(!can_run_together(&None, &d(&[0], Some(false))), "网络位置");
        assert_eq!(size_text(3 << 29), "1.5 GB");
        assert_eq!(size_text(1), "1 MB");
    }
}
