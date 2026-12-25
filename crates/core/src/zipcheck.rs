//! zip 传统加密（ZipCrypto）的密码预检。
//!
//! 每个 ZipCrypto 加密的文件前面有 12 字节的加密头，解密后最后一个字节应等于文件 CRC 的最高字节
//! （带数据描述符时是修改时间的高字节）。只算这 12 个字节就能排除约 255/256 的错误密码，每个密码不到一微秒，
//! 不用再让 7z.dll 去解压整个文件。文件是“仅存储”的大文件时，原来每个错误密码都要解密一遍整个文件，这里差别最大。
//! 通过预检的少数密码再交给 7z.dll 正式验证，所以结果和逐个试完全一致。

use std::io::{Read, Seek, SeekFrom};

use crate::naming::{self, Signature};

const CRC_TABLE: [u32; 256] = {
    let mut table = [0u32; 256];
    let mut i = 0;
    while i < 256 {
        let mut c = i as u32;
        let mut k = 0;
        while k < 8 {
            c = if c & 1 != 0 { 0xEDB8_8320 ^ (c >> 1) } else { c >> 1 };
            k += 1;
        }
        table[i] = c;
        i += 1;
    }
    table
};

fn crc_byte(crc: u32, b: u8) -> u32 {
    CRC_TABLE[((crc ^ b as u32) & 0xFF) as usize] ^ (crc >> 8)
}

struct Keys(u32, u32, u32);

impl Keys {
    fn new(password: &[u8]) -> Self {
        let mut k = Keys(0x1234_5678, 0x2345_6789, 0x3456_7890);
        for &b in password {
            k.update(b);
        }
        k
    }

    fn update(&mut self, b: u8) {
        self.0 = crc_byte(self.0, b);
        self.1 = self.1.wrapping_add(self.0 & 0xFF).wrapping_mul(134_775_813).wrapping_add(1);
        self.2 = crc_byte(self.2, (self.1 >> 24) as u8);
    }

    fn decrypt(&mut self, c: u8) -> u8 {
        let t = (self.2 | 2) & 0xFFFF;
        let p = c ^ ((t.wrapping_mul(t ^ 1) >> 8) & 0xFF) as u8;
        self.update(p);
        p
    }
}

/// 一个 ZipCrypto 加密文件的预检参数。
#[derive(Clone, Debug)]
pub struct ZipCryptoProbe {
    header: [u8; 12],
    /// 加密头最后一个字节允许的值：CRC 高字节和修改时间高字节。不同程序写的不一样，两个都接受。
    checks: [u8; 2],
    /// “仅存储”的文件：加密头之后的一小段密文，用来猜哪个密码更像对的。压缩过的文件为空。
    sample: Vec<u8>,
}

const SAMPLE_SIZE: u64 = 4096;

impl ZipCryptoProbe {
    /// 这个密码可能是对的。返回 false 时一定不对；返回 true 时还需正式验证。
    /// 非 ASCII 密码在 zip 里按什么编码算因程序而异，一律放行，交给 7z.dll 判断。
    pub fn may_match(&self, password: &str) -> bool {
        if !password.is_ascii() {
            return true;
        }
        let mut k = Keys::new(password.as_bytes());
        let mut last = 0;
        for &c in &self.header {
            last = k.decrypt(c);
        }
        self.checks.contains(&last)
    }

    /// 用这个密码解出的开头像不像正常文件。密码不对时解出来是均匀的随机数据；对的话通常有已知的文件头、
    /// 开头有成片的 0，或字节分布明显不均匀。只用来排先后，不用来排除密码。
    fn looks_structured(&self, password: &str) -> bool {
        if self.sample.is_empty() {
            return false;
        }
        let mut k = Keys::new(password.as_bytes());
        for &c in &self.header {
            k.decrypt(c);
        }
        let plain: Vec<u8> = self.sample.iter().map(|&c| k.decrypt(c)).collect();
        if naming::detect(&plain) != Signature::None || plain.iter().take(64).filter(|&&b| b == 0).count() >= 4 {
            return true;
        }
        if plain.len() < 1024 {
            return false;
        }
        // 卡方检验：随机数据约为 255，标准差约 23
        let mut counts = [0f64; 256];
        plain.iter().for_each(|&b| counts[b as usize] += 1.0);
        let expected = plain.len() as f64 / 256.0;
        counts.iter().map(|c| (c - expected).powi(2) / expected).sum::<f64>() > 400.0
    }

    /// 读出 zip 中央目录里第 index 项的加密头。这一项必须是 ZipCrypto 加密（不是 AES、不是强加密）的文件，
    /// 且解压后大小与 size 一致（用来确认和 7z.dll 的第 index 项是同一个文件）；否则返回 None，不做预检。
    pub fn read<S: Read + Seek>(s: &mut S, index: u32, size: Option<u64>) -> Option<ZipCryptoProbe> {
        read_probe(s, index, size)
    }
}

/// 按预检筛掉一定不对的密码，保持原来的顺序。
pub fn filter(probe: &ZipCryptoProbe, candidates: &[String]) -> Vec<String> {
    candidates.iter().filter(|c| probe.may_match(c)).cloned().collect()
}

/// 直接解压前挑密码用：通过预检的 ASCII 密码，解出的开头像正常文件的排在前面，其余保持原来的顺序。
/// 非 ASCII 密码不做预检，拿来直接解压多半是白费，不列入。
#[cfg_attr(not(windows), allow(dead_code))]
pub fn rank(probe: &ZipCryptoProbe, candidates: &[String]) -> Vec<String> {
    let mut list: Vec<String> = candidates.iter().filter(|c| c.is_ascii() && probe.may_match(c)).cloned().collect();
    list.sort_by_cached_key(|c| !probe.looks_structured(c));
    list
}

fn u16_at(b: &[u8], i: usize) -> Option<u64> {
    Some(u16::from_le_bytes(b.get(i..i + 2)?.try_into().ok()?) as u64)
}

fn u32_at(b: &[u8], i: usize) -> Option<u64> {
    Some(u32::from_le_bytes(b.get(i..i + 4)?.try_into().ok()?) as u64)
}

fn u64_at(b: &[u8], i: usize) -> Option<u64> {
    Some(u64::from_le_bytes(b.get(i..i + 8)?.try_into().ok()?))
}

fn read_exact_at<S: Read + Seek>(s: &mut S, pos: u64, len: usize) -> Option<Vec<u8>> {
    s.seek(SeekFrom::Start(pos)).ok()?;
    let mut buf = vec![0u8; len];
    s.read_exact(&mut buf).ok()?;
    Some(buf)
}

/// 中央目录的位置。
pub(crate) struct CentralDirectory {
    pub start: u64,
    pub size: u64,
    pub count: u64,
    /// 目录里记的位置加上它才是文件里的真实位置：zip 前面拼了其他数据时不为 0。
    /// 可能是“负数”（记的位置比实际大），所以一律用 wrapping_add。
    pub shift: u64,
    /// zip 的末尾（含注释）。
    pub end: u64,
}

pub(crate) fn find_central_directory<S: Read + Seek>(s: &mut S) -> Option<CentralDirectory> {
    let len = s.seek(SeekFrom::End(0)).ok()?;
    let tail_len = len.min(22 + 65535);
    let tail = read_exact_at(s, len - tail_len, tail_len as usize)?;
    let pos = (0..=tail.len().checked_sub(22)?).rev().find(|&i| tail[i..i + 4] == *b"PK\x05\x06")?;
    let eocd = len - tail_len + pos as u64;
    let e = &tail[pos..];
    let end = eocd + 22 + u16_at(e, 20)?;
    let (disk, count, size, offset) = (u16_at(e, 4)?, u16_at(e, 10)?, u32_at(e, 12)?, u32_at(e, 16)?);
    // 目录紧挨在结束记录前面，由此倒推真实位置
    let locate = |record: u64, count, size: u64, offset: u64| {
        let start = record.checked_sub(size)?;
        Some(CentralDirectory { start, size, count, shift: start.wrapping_sub(offset), end })
    };
    if count == 0xFFFF || size == 0xFFFF_FFFF || offset == 0xFFFF_FFFF {
        // zip64：前面紧挨着 zip64 结束记录定位器
        let loc_pos = eocd.checked_sub(20)?;
        let loc = read_exact_at(s, loc_pos, 20)?;
        if loc[..4] != *b"PK\x06\x07" {
            return None;
        }
        // 前面拼了其他数据时，定位器里记的位置不对，改看紧挨在定位器前面的
        for at in [Some(u64_at(&loc, 8)?), loc_pos.checked_sub(56)].into_iter().flatten() {
            let Some(z) = read_exact_at(s, at, 56) else { continue };
            if z[..4] == *b"PK\x06\x06" && u32_at(&z, 16)? == 0 {
                return locate(at, u64_at(&z, 32)?, u64_at(&z, 40)?, u64_at(&z, 48)?);
            }
        }
        return None;
    }
    if disk != 0 {
        return None;
    }
    locate(eocd, count, size, offset)
}

/// 目录里各项的本地头位置中最小的一个（目录里记的值，没有加 shift）。
pub(crate) fn min_local_offset(cd: &[u8], count: u64) -> Option<u64> {
    let mut p = 0usize;
    let mut min = None;
    for _ in 0..count {
        let h = cd.get(p..p + 46)?;
        if h[..4] != *b"PK\x01\x02" {
            return None;
        }
        let (name_len, extra_len, comment_len) = (u16_at(h, 28)? as usize, u16_at(h, 30)? as usize, u16_at(h, 32)? as usize);
        let extra = cd.get(p + 46 + name_len..p + 46 + name_len + extra_len)?;
        let (_, local) = zip64_values(extra, u32_at(h, 24)?, u32_at(h, 20)?, u32_at(h, 42)?)?;
        min = Some(min.map_or(local, |m: u64| m.min(local)));
        p += 46 + name_len + extra_len + comment_len;
    }
    min
}

/// 解压后大小和本地头位置，用 zip64 扩展字段补上放不下的值。
/// 扩展字段依次是解压后大小、压缩后大小、本地头位置，只有对应字段是 0xFFFFFFFF 时才出现。
fn zip64_values(extra: &[u8], mut unpacked: u64, packed32: u64, mut local: u64) -> Option<(u64, u64)> {
    let mut q = 0;
    while q + 4 <= extra.len() {
        let (id, n) = (u16_at(extra, q)?, u16_at(extra, q + 2)? as usize);
        let data = extra.get(q + 4..q + 4 + n)?;
        if id == 1 {
            let mut r = 0;
            if unpacked == 0xFFFF_FFFF {
                unpacked = u64_at(data, r)?;
                r += 8;
            }
            if packed32 == 0xFFFF_FFFF {
                r += 8;
            }
            if local == 0xFFFF_FFFF {
                local = u64_at(data, r)?;
            }
        }
        q += 4 + n;
    }
    Some((unpacked, local))
}

fn read_probe<S: Read + Seek>(s: &mut S, index: u32, size: Option<u64>) -> Option<ZipCryptoProbe> {
    let CentralDirectory { start: cd_start, size: cd_size, count, shift, .. } = find_central_directory(s)?;
    if index as u64 >= count || cd_size > 256 << 20 {
        return None;
    }
    let cd = read_exact_at(s, cd_start, cd_size as usize)?;
    let mut p = 0usize;
    for i in 0..=index {
        let h = cd.get(p..p + 46)?;
        if h[..4] != *b"PK\x01\x02" {
            return None;
        }
        let (name_len, extra_len, comment_len) = (u16_at(h, 28)? as usize, u16_at(h, 30)? as usize, u16_at(h, 32)? as usize);
        if i < index {
            p += 46 + name_len + extra_len + comment_len;
            continue;
        }
        let flags = u16_at(h, 8)?;
        let method = u16_at(h, 10)?;
        let mtime = u16_at(h, 12)?;
        let crc = u32_at(h, 16)?;
        let disk = u16_at(h, 34)?;
        // 加密但不是 AES（方法 99），也不是 PKWARE 强加密（标志位 6）
        if flags & 1 == 0 || flags & 0x40 != 0 || method == 99 || disk != 0 {
            return None;
        }
        let extra = cd.get(p + 46 + name_len..p + 46 + name_len + extra_len)?;
        let (unpacked, local) = zip64_values(extra, u32_at(h, 24)?, u32_at(h, 20)?, u32_at(h, 42)?)?;
        let local = local.wrapping_add(shift);
        if size.is_some_and(|sz| sz != unpacked) {
            return None;
        }
        let lh = read_exact_at(s, local, 30)?;
        if lh[..4] != *b"PK\x03\x04" {
            return None;
        }
        let data_start = local + 30 + u16_at(&lh, 26)? + u16_at(&lh, 28)?;
        let header: [u8; 12] = read_exact_at(s, data_start, 12)?.try_into().ok()?;
        let sample = if method == 0 { read_exact_at(s, data_start + 12, unpacked.min(SAMPLE_SIZE) as usize).unwrap_or_default() } else { Vec::new() };
        let by_crc = (crc >> 24) as u8;
        let by_time = (mtime >> 8) as u8;
        return Some(ZipCryptoProbe { header, checks: [by_crc, if flags & 8 != 0 { by_time } else { by_crc }], sample });
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    /// 按 ZipCrypto 规则加密，生成只有一个“仅存储”文件的 zip。
    fn make_zip(password: &str, content: &[u8], extra_files: usize) -> Vec<u8> {
        let crc = crc32fast::hash(content);
        let mut out = Vec::new();
        let mut cd = Vec::new();
        let mut entries = 0u16;
        let add = |out: &mut Vec<u8>, cd: &mut Vec<u8>, name: &str, encrypted: bool| {
            let offset = out.len() as u32;
            let mut data = Vec::new();
            if encrypted {
                let mut k = Keys::new(password.as_bytes());
                let mut head = [0x5Au8; 12];
                head[11] = (crc >> 24) as u8;
                for b in head.iter().chain(content) {
                    let t = (k.2 | 2) & 0xFFFF;
                    let ks = ((t.wrapping_mul(t ^ 1) >> 8) & 0xFF) as u8;
                    data.push(b ^ ks);
                    k.update(*b);
                }
            } else {
                data.extend_from_slice(content);
            }
            let flags: u16 = if encrypted { 1 } else { 0 };
            let mut common = Vec::new();
            common.extend_from_slice(&20u16.to_le_bytes());
            common.extend_from_slice(&flags.to_le_bytes());
            common.extend_from_slice(&0u16.to_le_bytes()); // 仅存储
            common.extend_from_slice(&0x1234u16.to_le_bytes());
            common.extend_from_slice(&0x5678u16.to_le_bytes());
            common.extend_from_slice(&crc.to_le_bytes());
            common.extend_from_slice(&(data.len() as u32).to_le_bytes());
            common.extend_from_slice(&(content.len() as u32).to_le_bytes());
            common.extend_from_slice(&(name.len() as u16).to_le_bytes());
            common.extend_from_slice(&0u16.to_le_bytes());
            out.extend_from_slice(b"PK\x03\x04");
            out.extend_from_slice(&common);
            out.extend_from_slice(name.as_bytes());
            out.extend_from_slice(&data);
            cd.extend_from_slice(b"PK\x01\x02");
            cd.extend_from_slice(&20u16.to_le_bytes());
            cd.extend_from_slice(&common);
            cd.extend_from_slice(&[0u8; 6]); // 注释长度、磁盘号、内部属性
            cd.extend_from_slice(&0u32.to_le_bytes());
            cd.extend_from_slice(&offset.to_le_bytes());
            cd.extend_from_slice(name.as_bytes());
        };
        for i in 0..extra_files {
            add(&mut out, &mut cd, &format!("plain{i}.txt"), false);
            entries += 1;
        }
        add(&mut out, &mut cd, "secret.bin", true);
        entries += 1;
        let cd_offset = out.len() as u32;
        out.extend_from_slice(&cd);
        out.extend_from_slice(b"PK\x05\x06");
        out.extend_from_slice(&[0u8; 4]);
        out.extend_from_slice(&entries.to_le_bytes());
        out.extend_from_slice(&entries.to_le_bytes());
        out.extend_from_slice(&(cd.len() as u32).to_le_bytes());
        out.extend_from_slice(&cd_offset.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out
    }

    #[test]
    fn rejects_most_wrong_passwords() {
        let zip = make_zip("correct horse", b"hello world, hello zip", 2);
        let probe = ZipCryptoProbe::read(&mut Cursor::new(&zip), 2, Some(22)).expect("应能读出加密头");
        assert!(probe.may_match("correct horse"));
        let wrong: Vec<String> = (0..10_000).map(|i| format!("pw{i}")).collect();
        let passed = filter(&probe, &wrong).len();
        assert!(passed < 200, "通过预检的错误密码太多：{passed}");
        // 非 ASCII 密码一律放行
        assert!(probe.may_match("密码"));
    }

    /// “仅存储”的文件：排在前面的错误密码碰巧通过预检时，像正常文件的那个仍排第一。
    #[test]
    fn ranks_structured_first() {
        let noise = |n: usize| {
            let mut x = 88172645463325252u64;
            (0..n).map(move |_| {
                x ^= x << 13;
                x ^= x >> 7;
                x ^= x << 17;
                x as u8
            })
        };
        let mut mp4 = b"\0\0\0\x20ftypisom\0\0\x02\0isomiso2avc1mp41".to_vec();
        mp4.extend(noise(8000));
        let mut sevenz = vec![0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4];
        sevenz.extend(noise(8000));
        let text = "plain text ".repeat(500).into_bytes();
        for content in [mp4, sevenz, text] {
            let zip = make_zip("right", &content, 0);
            let probe = ZipCryptoProbe::read(&mut Cursor::new(&zip), 0, Some(content.len() as u64)).unwrap();
            let mut list: Vec<String> = (0..2000).map(|i| format!("pw{i}")).collect();
            list.push("密码".into());
            list.push("right".into());
            let ranked = rank(&probe, &list);
            assert!(ranked.len() > 1, "应有碰巧通过预检的错误密码");
            assert_eq!(ranked[0], "right");
            assert!(!ranked.contains(&"密码".to_string()));
        }
    }

    /// Info-ZIP（zip -P）写的压缩包带数据描述符，校验字节取修改时间的高字节。
    #[test]
    fn infozip_archives() {
        let dir = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/zipcrypto");
        for (name, password, entries) in [("infozip-stored.zip", "test123", [2000u64, 6]), ("infozip-deflate.zip", "abc", [6, 2000])] {
            let data = std::fs::read(dir.join(name)).unwrap();
            for (i, size) in entries.iter().enumerate() {
                let probe = ZipCryptoProbe::read(&mut Cursor::new(&data), i as u32, Some(*size)).expect(name);
                assert!(probe.may_match(password), "{name} 第 {i} 项");
                let wrong: Vec<String> = (0..10_000).map(|i| format!("x{i}")).collect();
                assert!(filter(&probe, &wrong).len() < 200, "{name}");
            }
        }
    }

    #[test]
    fn needs_matching_entry() {
        let zip = make_zip("x", b"abc", 1);
        // 第 0 项没加密，大小不符，越界：都不做预检
        assert!(ZipCryptoProbe::read(&mut Cursor::new(&zip), 0, Some(3)).is_none());
        assert!(ZipCryptoProbe::read(&mut Cursor::new(&zip), 1, Some(4)).is_none());
        assert!(ZipCryptoProbe::read(&mut Cursor::new(&zip), 5, None).is_none());
        assert!(ZipCryptoProbe::read(&mut Cursor::new(&zip), 1, Some(3)).is_some());
        // 前面多了自解压程序之类的数据
        let mut sfx = vec![0u8; 1000];
        sfx.extend_from_slice(&zip);
        let probe = ZipCryptoProbe::read(&mut Cursor::new(&sfx), 1, Some(3)).expect("应能处理前置数据");
        assert!(probe.may_match("x"));
        // 不是 zip
        assert!(ZipCryptoProbe::read(&mut Cursor::new(b"not a zip at all, definitely not".to_vec()), 0, None).is_none());
    }
}
