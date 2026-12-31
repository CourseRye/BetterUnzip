//! 判断一组分卷是否齐了。监视文件夹时分卷一个一个下载完，没齐就解压只会失败，还白读白写一遍。
//! 能从文件里读出答案的（7z 记着总长度，zip 和 rar 的末尾有结束标记）以文件为准；
//! 读不出的看大小：分卷通常除最后一卷外都一样大，最后一卷更小就是齐了。

use std::fs::{self, File};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};

use crate::naming::{self, Signature};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum VolumeState {
    Complete,
    Incomplete,
    /// 目前的几卷是连续的，但看不出后面还有没有。
    Unknown,
}

/// zip 目录结尾的固定部分长度，后面最多跟 64 KB 注释。
const EOCD_SIZE: usize = 22;

fn name_of(p: &Path) -> String {
    p.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default()
}

fn size_of(p: &Path) -> u64 {
    fs::metadata(p).map(|m| m.len()).unwrap_or(0)
}

fn read_tail(p: &Path, n: u64) -> Vec<u8> {
    let read = || -> std::io::Result<Vec<u8>> {
        let mut f = File::open(p)?;
        let len = f.metadata()?.len();
        f.seek(SeekFrom::Start(len.saturating_sub(n)))?;
        let mut v = Vec::new();
        f.take(n).read_to_end(&mut v)?;
        Ok(v)
    };
    read().unwrap_or_default()
}

/// zip 目录结尾里记的“本卷编号”（从 0 开始），也就是前面还有几卷；没有目录结尾时返回 None。
fn zip_last_disk(p: &Path) -> Option<u16> {
    let tail = read_tail(p, (EOCD_SIZE + 0xFFFF) as u64);
    (0..=tail.len().checked_sub(EOCD_SIZE)?).rev().find_map(|i| {
        let comment = u16::from_le_bytes([tail[i + 20], tail[i + 21]]) as usize;
        (tail[i..].starts_with(b"PK\x05\x06") && i + EOCD_SIZE + comment == tail.len()).then(|| u16::from_le_bytes([tail[i + 4], tail[i + 5]]))
    })
}

/// 7z 开头记着目录的位置和大小，目录在最末尾，由此得到整个压缩包的长度。
fn seven_zip_total(first: &Path) -> Option<u64> {
    let mut h = [0u8; 32];
    File::open(first).ok()?.read_exact(&mut h).ok()?;
    let num = |i: usize| u64::from_le_bytes(h[i..i + 8].try_into().unwrap());
    num(12).checked_add(num(20))?.checked_add(32)
}

/// rar 每一卷的末尾有结束块，写着后面还有没有分卷。文件名加密时读不出，返回 None。
fn rar_is_last(tail: &[u8]) -> Option<bool> {
    let n = tail.len();
    (0..n.saturating_sub(6)).find_map(|i| {
        let b = &tail[i..];
        // RAR5：CRC32、长度、类型 5、块标记、结束标记
        if b.len() >= 8 && b[4] as usize + 5 == b.len() && b[5] == 5 && b[6] & 3 == 0 {
            let crc = u32::from_le_bytes([b[0], b[1], b[2], b[3]]);
            if crc == crc32fast::hash(&b[4..]) {
                return Some(b[7] & 1 == 0);
            }
        }
        // RAR4：CRC16、类型 0x7B、标记、长度
        if b[2] == 0x7B && u16::from_le_bytes([b[5], b[6]]) as usize == b.len() {
            let crc = u16::from_le_bytes([b[0], b[1]]);
            if crc == crc32fast::hash(&b[2..]) as u16 {
                return Some(b[3] & 1 == 0);
            }
        }
        None
    })
}

/// members 是同一组的全部文件（collector::group 的结果）。
pub fn state(members: &[PathBuf]) -> VolumeState {
    let as_state = |ok: bool| if ok { VolumeState::Complete } else { VolumeState::Incomplete };
    let mut numbers: Vec<u64> = members.iter().filter_map(|p| naming::volume_number(&name_of(p))).collect();
    numbers.sort_unstable();
    let contiguous = numbers.iter().enumerate().all(|(i, n)| *n == i as u64 + 1);

    let group = members.first().and_then(|p| naming::guess_first_volume(&name_of(p))).unwrap_or_default();
    if group.to_lowercase().ends_with(".zip") {
        // .z01、.z02 … 加上最后的 .zip；单独的 .zip 也走这里
        let Some(zip) = members.iter().find(|p| naming::volume_number(&name_of(p)).is_none()) else { return VolumeState::Incomplete };
        // 0xFFFF 表示真正的编号在 zip64 里，这里不细读，按现有的几卷算
        let before = zip_last_disk(zip).filter(|n| *n != 0xFFFF).map_or(numbers.len(), |n| n as usize);
        return as_state(contiguous && numbers.len() >= before);
    }
    if numbers.is_empty() {
        return VolumeState::Complete;
    }
    if !contiguous {
        return VolumeState::Incomplete;
    }
    let (first, last) = (&members[0], &members[members.len() - 1]);
    let exact = match naming::detect_file(first) {
        Signature::SevenZip => seven_zip_total(first).map(|total| members.iter().map(|p| size_of(p)).sum::<u64>() >= total),
        Signature::Zip => zip_last_disk(last).map(|_| true),
        _ => rar_is_last(&read_tail(last, 32)),
    };
    match exact {
        Some(ok) => as_state(ok),
        None if members.len() > 1 && size_of(last) < size_of(first) => VolumeState::Complete,
        None => VolumeState::Unknown,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use VolumeState::*;

    #[test]
    fn rar_end_block() {
        // 真实 rar 文件的结尾
        assert_eq!(rar_is_last(&[9, 9, 0x1D, 0x77, 0x56, 0x51, 3, 5, 4, 0]), Some(true));
        assert_eq!(rar_is_last(&[9, 9, 0xC4, 0x3D, 0x7B, 0x00, 0x40, 7, 0]), Some(true));
        // 后面还有分卷
        let mut v5 = vec![3u8, 5, 4, 1];
        v5.splice(0..0, crc32fast::hash(&v5).to_le_bytes());
        assert_eq!(rar_is_last(&v5), Some(false));
        let mut v4 = vec![0x7Bu8, 0x01, 0x40, 7, 0];
        v4.splice(0..0, (crc32fast::hash(&v4) as u16).to_le_bytes());
        assert_eq!(rar_is_last(&v4), Some(false));
        assert_eq!(rar_is_last(&[0; 32]), None);
        assert_eq!(rar_is_last(&[]), None);
    }

    #[test]
    fn states() {
        let dir = std::env::temp_dir().join(format!("bu-volumes-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let put = |name: &str, data: &[u8]| {
            fs::write(dir.join(name), data).unwrap();
            dir.join(name)
        };
        // 7z 记着总长度：两卷一样大也能判断
        let mut head = b"7z\xBC\xAF\x27\x1C\0\x04\0\0\0\0".to_vec();
        head.extend_from_slice(&150u64.to_le_bytes());
        head.extend_from_slice(&18u64.to_le_bytes());
        head.resize(100, 0);
        let (a, b) = (put("a.7z.001", &head), put("a.7z.002", &[0; 100]));
        assert_eq!(state(&[a.clone()]), Incomplete);
        assert_eq!(state(&[a, b]), Complete);

        // .z01 式：zip 里记着前面有 2 卷
        let mut eocd = b"PK\x05\x06\x02\0".to_vec();
        eocd.resize(EOCD_SIZE, 0);
        let (z, z1, z2) = (put("b.zip", &eocd), put("b.z01", &[1; 50]), put("b.z02", &[1; 50]));
        assert_eq!(state(&[z1.clone(), z2.clone()]), Incomplete);
        assert_eq!(state(&[z.clone(), z2.clone()]), Incomplete);
        assert_eq!(state(&[z.clone(), z1.clone()]), Incomplete);
        assert_eq!(state(&[z, z1, z2]), Complete);
        eocd[4] = 0;
        assert_eq!(state(&[put("single.zip", &eocd)]), Complete);
        assert_eq!(state(&[put("broken.zip", b"x")]), Complete, "不是分卷，不用等");

        // 读不出结束标记：看连续和大小
        let p: Vec<PathBuf> = [(1, 100), (2, 100), (3, 40)].iter().map(|(i, n)| put(&format!("c.part{i}.rar"), &vec![7u8; *n])).collect();
        assert_eq!(state(&p[..1]), Unknown);
        assert_eq!(state(&p[..2]), Unknown);
        assert_eq!(state(&[p[0].clone(), p[2].clone()]), Incomplete);
        assert_eq!(state(&p[1..]), Incomplete);
        assert_eq!(state(&p), Complete);
        let _ = fs::remove_dir_all(&dir);
    }
}
