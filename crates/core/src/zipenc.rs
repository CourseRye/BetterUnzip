//! 识别 zip 文件名的编码。zip 只有一个“是否 UTF-8”的标志位，没有标志时各软件写入的编码不一，
//! 7-Zip 默认按系统代码页解读，遇到日文包或未加标志的 UTF-8 包就会乱码。
//! 这里直接读取中央目录里的原始文件名字节，按 UTF-8、GBK、Shift-JIS 依次严格解码判断。

use std::fs::File;
use std::io::{self, Read, Seek, SeekFrom};
use std::path::Path;

use encoding_rs::{Encoding, GBK, SHIFT_JIS};

/// 返回 7-Zip 需要的代码页；不需要指定或无法判断时返回 None。
pub fn detect(zip: &Path) -> Option<u32> {
    let (names, all_utf8) = read_raw_names(zip).ok()?;
    if all_utf8 {
        return None;
    }
    let non_ascii: Vec<&Vec<u8>> = names.iter().filter(|n| n.iter().any(|&b| b >= 0x80)).collect();
    if non_ascii.is_empty() {
        return None;
    }
    if non_ascii.iter().all(|n| std::str::from_utf8(n).is_ok()) {
        return Some(65001);
    }
    let gbk = decode_all(&non_ascii, GBK);
    let sjis = decode_all(&non_ascii, SHIFT_JIS);
    match (gbk, sjis) {
        (Some(_), None) => Some(936),
        (None, Some(_)) => Some(932),
        (None, None) => None,
        // 两种都能解码时打分：日文名里通常有假名，按 GBK 解读会变成大量生僻字
        (Some(g), Some(s)) => Some(if score(&s, true) > score(&g, false) { 932 } else { 936 }),
    }
}

fn decode_all(names: &[&Vec<u8>], enc: &'static Encoding) -> Option<String> {
    let mut out = String::new();
    for n in names {
        out.push_str(&enc.decode_without_bom_handling_and_without_replacement(n)?);
    }
    Some(out)
}

fn score(text: &str, japanese: bool) -> f64 {
    let mut s = 0.0;
    let mut len = 0usize;
    for c in text.chars() {
        len += 1;
        let u = c as u32;
        if (0x3040..=0x30FF).contains(&u) {
            s += if japanese { 2.0 } else { 0.0 }; // 假名
        } else if (0x4E00..=0x9FFF).contains(&u) {
            s += 1.0; // 常用汉字区
        } else if (0xFF61..=0xFF9F).contains(&u) {
            s -= 1.0; // 半角片假名，乱码时常见
        } else if (0xE000..=0xF8FF).contains(&u) {
            s -= 3.0; // 私用区，必定是乱码
        }
    }
    s / len.max(1) as f64
}

/// 读取中央目录中的原始文件名，以及是否每一项都带有 UTF-8 标志。
pub fn read_raw_names(path: &Path) -> io::Result<(Vec<Vec<u8>>, bool)> {
    let bad = || io::Error::new(io::ErrorKind::InvalidData, "不支持的 zip 目录");
    let mut f = File::open(path)?;
    let len = f.metadata()?.len();
    let tail_size = len.min(22 + 65535) as usize;
    let mut tail = vec![0u8; tail_size];
    f.seek(SeekFrom::Start(len - tail_size as u64))?;
    f.read_exact(&mut tail)?;
    if tail_size < 22 {
        return Err(bad());
    }
    let eocd = (0..=tail_size - 22).rev().find(|&i| tail[i..i + 4] == [0x50, 0x4B, 5, 6]).ok_or_else(bad)?;
    let u16_at = |b: &[u8], p: usize| u16::from_le_bytes([b[p], b[p + 1]]);
    let u32_at = |b: &[u8], p: usize| u32::from_le_bytes([b[p], b[p + 1], b[p + 2], b[p + 3]]);
    let count = u16_at(&tail, eocd + 10);
    let cd_size = u32_at(&tail, eocd + 12);
    let eocd_pos = len - tail_size as u64 + eocd as u64;
    // 以目录结尾的位置倒推中央目录起点，兼容压缩包前面拼接了其他数据的情况
    if cd_size == 0xFFFF_FFFF || count == 0xFFFF || (cd_size as u64) > eocd_pos {
        return Err(bad());
    }
    let mut cd = vec![0u8; cd_size as usize];
    f.seek(SeekFrom::Start(eocd_pos - cd_size as u64))?;
    f.read_exact(&mut cd)?;

    let mut names = Vec::new();
    let mut all_utf8 = true;
    let mut p = 0usize;
    for _ in 0..count {
        if p + 46 > cd.len() || u32_at(&cd, p) != 0x0201_4B50 {
            break;
        }
        let flags = u16_at(&cd, p + 8);
        let name_len = u16_at(&cd, p + 28) as usize;
        let extra_len = u16_at(&cd, p + 30) as usize;
        let comment_len = u16_at(&cd, p + 32) as usize;
        if p + 46 + name_len > cd.len() {
            break;
        }
        names.push(cd[p + 46..p + 46 + name_len].to_vec());
        if flags & 0x0800 == 0 {
            all_utf8 = false;
        }
        p += 46 + name_len + extra_len + comment_len;
    }
    if names.is_empty() {
        all_utf8 = false;
    }
    Ok((names, all_utf8))
}
