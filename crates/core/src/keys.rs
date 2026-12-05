//! 7z 加密的密码预检与密钥缓存。
//!
//! 7z 用“密码 + 盐”反复做 2^19 次 SHA-256 得到密钥，每试一个密码约 7 毫秒，这是 7z 慢的根本原因。
//! 7-Zip 默认不加盐，所以同一个密码在所有 7z 压缩包里得到的密钥都一样：算一次存起来，以后直接用。
//! 有了密钥，只需解密加密数据的第一个 16 字节，看开头是否像 LZMA/LZMA2 数据，就能排除绝大多数错误密码，
//! 每个密码只要几微秒。通过预检的少数密码再交给 7z.dll 正式验证，所以结果和逐个试完全一致。

use std::collections::HashMap;
use std::fs::{self, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::{LazyLock, Mutex, RwLock};

use aes::cipher::{BlockDecrypt, KeyInit};
use base64::Engine as _;
use sha2::{Digest, Sha256};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum NextCoder {
    Lzma,
    Lzma2,
    /// 只加密、不压缩的小头部。
    Header,
}

/// 一个 7z 压缩包第一段加密数据的预检参数。
#[derive(Clone, Debug)]
pub struct KeyProbe {
    pub cycles: u32,
    pub salt: Vec<u8>,
    iv: [u8; 16],
    first_block: [u8; 16],
    next: NextCoder,
    unpack_size: u64,
}

type R<T> = Result<T, ()>;

impl KeyProbe {
    /// 这个密钥可能是对的。返回 false 时一定不对；返回 true 时还需正式验证。
    /// 只检查解密后第一个字节等少数几个必然成立的条件，不会把对的密码排除掉。
    pub fn may_match(&self, key: &[u8; 32]) -> bool {
        let cipher = aes::Aes256::new(key.into());
        let mut block = aes::Block::from(self.first_block);
        cipher.decrypt_block(&mut block);
        let mut plain = [0u8; 16];
        for i in 0..16 {
            plain[i] = block[i] ^ self.iv[i];
        }
        let b = plain[0];
        match self.next {
            NextCoder::Lzma => return b == 0, // LZMA 数据的第一个字节总是 0
            // 头部以 kHeader 开始，后面是属性、数据或文件信息
            NextCoder::Header => return b == 0x01 && (0x02..=0x05).contains(&plain[1]),
            NextCoder::Lzma2 => {}
        }
        // LZMA2 的第一块必须重置字典：0 是空数据，1 是不压缩的块，0xE0 起是带属性的 LZMA 块；
        // 块里写的解压后大小不会超过整段数据的大小
        if b == 0 {
            return self.unpack_size == 0;
        }
        if b == 1 {
            return (((plain[1] as u64) << 8) | plain[2] as u64) + 1 <= self.unpack_size;
        }
        if b < 0xE0 {
            return false;
        }
        let chunk = ((((b & 0x1F) as u64) << 16) | ((plain[1] as u64) << 8) | plain[2] as u64) + 1;
        let props = plain[5];
        chunk <= self.unpack_size && props < 225 && props % 9 + props / 9 % 5 <= 4
    }

    /// 读取 7z 文件开头和头部，找到第一段加密数据；不是这类 7z、或任何地方读不懂时返回 None。
    pub fn read<S: Read + Seek>(s: &mut S) -> Option<KeyProbe> {
        read_probe(s).ok().flatten()
    }
}

const SIGNATURE: [u8; 6] = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
const AES_ID: &[u8] = &[0x06, 0xF1, 0x07, 0x01];
const LZMA_ID: &[u8] = &[0x03, 0x01, 0x01];
const LZMA2_ID: &[u8] = &[0x21];

fn read_at<S: Read + Seek>(s: &mut S, offset: u64, count: usize) -> R<Vec<u8>> {
    let len = s.seek(SeekFrom::End(0)).map_err(|_| ())?;
    if offset.checked_add(count as u64).is_none_or(|end| end > len) {
        return Err(());
    }
    s.seek(SeekFrom::Start(offset)).map_err(|_| ())?;
    let mut buf = vec![0u8; count];
    s.read_exact(&mut buf).map_err(|_| ())?;
    Ok(buf)
}

fn read_probe<S: Read + Seek>(s: &mut S) -> R<Option<KeyProbe>> {
    let start = read_at(s, 0, 32)?;
    if start[..6] != SIGNATURE {
        return Ok(None);
    }
    let next_offset = i64::from_le_bytes(start[12..20].try_into().unwrap());
    let next_size = i64::from_le_bytes(start[20..28].try_into().unwrap());
    let next_crc = u32::from_le_bytes(start[28..32].try_into().unwrap());
    if next_size <= 0 || next_size > 64 << 20 || next_offset < 0 {
        return Ok(None);
    }
    let mut header = read_at(s, 32 + next_offset as u64, next_size as usize)?;
    if crc32fast::hash(&header) != next_crc {
        return Ok(None);
    }
    let mut r = Reader::new(&header);
    let mut id = r.byte()?;
    if id == 0x17 {
        // 压缩（可能也加密）过的头部
        let info = read_streams_info(&mut r)?;
        if info.folders.is_empty() {
            return Ok(None);
        }
        if let Some(p) = find_probe(s, &info, 0, true)? {
            return Ok(Some(p));
        }
        if info.folders[0].coders.iter().any(|c| c.id == AES_ID) {
            return Ok(None);
        }
        header = decode_header(s, &info)?;
        r = Reader::new(&header);
        id = r.byte()?;
    }
    if id != 0x01 {
        return Ok(None);
    }
    loop {
        match r.byte()? {
            0x02 => {
                // 压缩包属性
                while r.byte()? != 0 {
                    let n = r.number()?;
                    r.skip(n)?;
                }
            }
            0x04 => {
                let info = read_streams_info(&mut r)?;
                for i in 0..info.folders.len() {
                    if let Some(p) = find_probe(s, &info, i, false)? {
                        return Ok(Some(p));
                    }
                }
                return Ok(None);
            }
            _ => return Ok(None),
        }
    }
}

#[derive(Default)]
struct Coder {
    id: Vec<u8>,
    num_in: usize,
    num_out: usize,
    props: Vec<u8>,
}

#[derive(Default)]
struct Folder {
    coders: Vec<Coder>,
    bind: Vec<(usize, usize)>,
    packed: Vec<usize>,
    unpack_sizes: Vec<u64>,
    crc: Option<u32>,
}

impl Folder {
    fn total_out(&self) -> usize {
        self.coders.iter().map(|c| c.num_out).sum()
    }
}

#[derive(Default)]
struct StreamsInfo {
    pack_pos: u64,
    pack_sizes: Vec<u64>,
    folders: Vec<Folder>,
}

fn read_streams_info(r: &mut Reader) -> R<StreamsInfo> {
    let mut info = StreamsInfo::default();
    loop {
        match r.byte()? {
            0x00 | 0x08 => return Ok(info), // 后面的子流信息用不到
            0x06 => {
                info.pack_pos = r.number()?;
                let n = r.number()? as usize;
                loop {
                    match r.byte()? {
                        0 => break,
                        0x09 => {
                            for _ in 0..n {
                                info.pack_sizes.push(r.number()?);
                            }
                        }
                        0x0A => {
                            read_digests(r, n)?;
                        }
                        _ => {
                            let k = r.number()?;
                            r.skip(k)?;
                        }
                    }
                }
            }
            0x07 => {
                if r.byte()? != 0x0B {
                    return Err(());
                }
                let n = r.number()? as usize;
                if n > 1 << 20 || r.byte()? != 0 {
                    return Err(()); // 外部数据，不支持
                }
                for _ in 0..n {
                    info.folders.push(read_folder(r)?);
                }
                if r.byte()? != 0x0C {
                    return Err(());
                }
                for f in info.folders.iter_mut() {
                    for _ in 0..f.total_out() {
                        f.unpack_sizes.push(r.number()?);
                    }
                }
                loop {
                    match r.byte()? {
                        0 => break,
                        0x0A => {
                            let crcs = read_digests(r, n)?;
                            for (f, c) in info.folders.iter_mut().zip(crcs) {
                                f.crc = c;
                            }
                        }
                        _ => {
                            let k = r.number()?;
                            r.skip(k)?;
                        }
                    }
                }
            }
            _ => return Err(()),
        }
    }
}

fn read_digests(r: &mut Reader, n: usize) -> R<Vec<Option<u32>>> {
    let mut defined = vec![false; n];
    if r.byte()? != 0 {
        defined.fill(true);
    } else {
        let (mut mask, mut b) = (0u8, 0u8);
        for d in defined.iter_mut() {
            if mask == 0 {
                b = r.byte()?;
                mask = 0x80;
            }
            *d = b & mask != 0;
            mask >>= 1;
        }
    }
    defined.into_iter().map(|d| if d { r.u32().map(Some) } else { Ok(None) }).collect()
}

fn read_folder(r: &mut Reader) -> R<Folder> {
    let mut f = Folder::default();
    let num_coders = r.number()? as usize;
    if num_coders > 64 {
        return Err(());
    }
    for _ in 0..num_coders {
        let flag = r.byte()?;
        if flag & 0x80 != 0 {
            return Err(());
        }
        let mut c = Coder { id: r.bytes((flag & 0x0F) as usize)?, num_in: 1, num_out: 1, props: Vec::new() };
        if flag & 0x10 != 0 {
            c.num_in = r.number()? as usize;
            c.num_out = r.number()? as usize;
            if c.num_in > 64 || c.num_out > 64 {
                return Err(());
            }
        }
        if flag & 0x20 != 0 {
            let n = r.number()? as usize;
            c.props = r.bytes(n)?;
        }
        f.coders.push(c);
    }
    let total_in: usize = f.coders.iter().map(|c| c.num_in).sum();
    for _ in 0..f.total_out().saturating_sub(1) {
        let a = r.number()? as usize;
        let b = r.number()? as usize;
        f.bind.push((a, b));
    }
    let num_packed = total_in.checked_sub(f.bind.len()).ok_or(())?;
    if num_packed == 1 {
        if let Some(i) = (0..total_in).find(|i| f.bind.iter().all(|b| b.0 != *i)) {
            f.packed.push(i);
        }
    } else {
        for _ in 0..num_packed {
            f.packed.push(r.number()? as usize);
        }
    }
    Ok(f)
}

/// 第 index 段数据如果是“AES → LZMA/LZMA2”，读出解密需要的参数和第一个加密块。
fn find_probe<S: Read + Seek>(s: &mut S, info: &StreamsInfo, index: usize, is_header: bool) -> R<Option<KeyProbe>> {
    let f = &info.folders[index];
    let (mut in_start, mut out_start) = (0usize, 0usize);
    for coder in &f.coders {
        if coder.id == AES_ID && coder.num_in == 1 && coder.num_out == 1 {
            let Some(packed_slot) = f.packed.iter().position(|&p| p == in_start) else { return Ok(None) };
            let (next, unpack) = match f.bind.iter().find(|b| b.1 == out_start) {
                None => {
                    // AES 的输出就是最终结果：只有头部可以这样检查
                    if !is_header {
                        return Ok(None);
                    }
                    (NextCoder::Header, *f.unpack_sizes.get(out_start).ok_or(())?)
                }
                Some(&(bind_in, _)) => {
                    let (next, next_out) = coder_of_in(f, bind_in)?;
                    let kind = if next.id == LZMA_ID {
                        NextCoder::Lzma
                    } else if next.id == LZMA2_ID {
                        NextCoder::Lzma2
                    } else {
                        return Ok(None);
                    };
                    (kind, *f.unpack_sizes.get(next_out).ok_or(())?)
                }
            };
            let Some((cycles, salt, iv)) = parse_aes_props(&coder.props) else { return Ok(None) };
            let stream: usize = info.folders[..index].iter().map(|x| x.packed.len()).sum::<usize>() + packed_slot;
            if stream >= info.pack_sizes.len() || info.pack_sizes[stream] < 16 {
                return Ok(None);
            }
            let offset = 32 + info.pack_pos + info.pack_sizes[..stream].iter().sum::<u64>();
            let block = read_at(s, offset, 16)?;
            return Ok(Some(KeyProbe { cycles, salt, iv, first_block: block.try_into().unwrap(), next, unpack_size: unpack }));
        }
        in_start += coder.num_in;
        out_start += coder.num_out;
    }
    Ok(None)
}

/// 某个输入流属于哪个编码器，以及这个编码器第一个输出流的编号。
fn coder_of_in(f: &Folder, in_index: usize) -> R<(&Coder, usize)> {
    let (mut start, mut out_start) = (0, 0);
    for c in &f.coders {
        if in_index < start + c.num_in {
            return Ok((c, out_start));
        }
        start += c.num_in;
        out_start += c.num_out;
    }
    Err(())
}

fn parse_aes_props(p: &[u8]) -> Option<(u32, Vec<u8>, [u8; 16])> {
    let mut iv = [0u8; 16];
    let b0 = *p.first()?;
    let cycles = (b0 & 0x3F) as u32;
    if cycles > 30 && cycles != 0x3F {
        return None;
    }
    if b0 & 0xC0 == 0 {
        return Some((cycles, Vec::new(), iv));
    }
    let b1 = *p.get(1)?;
    let salt_size = ((b0 >> 7) & 1) as usize + (b1 >> 4) as usize;
    let iv_size = ((b0 >> 6) & 1) as usize + (b1 & 0x0F) as usize;
    if 2 + salt_size + iv_size > p.len() || iv_size > 16 {
        return None;
    }
    let salt = p[2..2 + salt_size].to_vec();
    iv[..iv_size].copy_from_slice(&p[2 + salt_size..2 + salt_size + iv_size]);
    Some((cycles, salt, iv))
}

/// 只压缩、没加密的头部：用 LZMA 解开，并核对 CRC。
fn decode_header<S: Read + Seek>(s: &mut S, info: &StreamsInfo) -> R<Vec<u8>> {
    let f = &info.folders[0];
    if f.coders.len() != 1 || f.coders[0].id != LZMA_ID || info.pack_sizes.is_empty() || f.coders[0].props.len() != 5 {
        return Err(());
    }
    let size = *f.unpack_sizes.first().ok_or(())?;
    if size > 64 << 20 || info.pack_sizes[0] > 64 << 20 {
        return Err(());
    }
    let packed = read_at(s, 32 + info.pack_pos, info.pack_sizes[0] as usize)?;
    let mut input = f.coders[0].props.clone();
    input.extend_from_slice(&packed);
    let mut out = Vec::with_capacity(size as usize);
    let opts = lzma_rs::decompress::Options {
        unpacked_size: lzma_rs::decompress::UnpackedSize::UseProvided(Some(size)),
        ..Default::default()
    };
    lzma_rs::lzma_decompress_with_options(&mut &input[..], &mut out, &opts).map_err(|_| ())?;
    if let Some(crc) = f.crc {
        if crc32fast::hash(&out) != crc {
            return Err(());
        }
    }
    Ok(out)
}

struct Reader<'a> {
    b: &'a [u8],
    p: usize,
}

impl<'a> Reader<'a> {
    fn new(b: &'a [u8]) -> Self {
        Self { b, p: 0 }
    }
    fn byte(&mut self) -> R<u8> {
        let v = *self.b.get(self.p).ok_or(())?;
        self.p += 1;
        Ok(v)
    }
    fn bytes(&mut self, n: usize) -> R<Vec<u8>> {
        let end = self.p.checked_add(n).filter(|&e| e <= self.b.len()).ok_or(())?;
        let v = self.b[self.p..end].to_vec();
        self.p = end;
        Ok(v)
    }
    fn skip(&mut self, n: u64) -> R<()> {
        if n > (self.b.len() - self.p) as u64 {
            return Err(());
        }
        self.p += n as usize;
        Ok(())
    }
    fn u32(&mut self) -> R<u32> {
        Ok(u32::from_le_bytes(self.bytes(4)?.try_into().unwrap()))
    }
    /// 7z 的变长整数：第一个字节的高位有几个 1，后面就跟几个字节。
    fn number(&mut self) -> R<u64> {
        let first = self.byte()?;
        let mut mask = 0x80u8;
        let mut value = 0u64;
        for i in 0..8 {
            if first & mask == 0 {
                let high = (first & mask.wrapping_sub(1)) as u64;
                return Ok(value | (high << (8 * i)));
            }
            value |= (self.byte()? as u64) << (8 * i);
            mask >>= 1;
        }
        Ok(value)
    }
}

/// 与 7-Zip 相同的密钥派生：SHA-256(盐 + UTF-16 密码 + 8 字节计数器) 重复 2^cycles 次。
/// 把很多轮拼进一个缓冲区一次送进去，速度和 7-Zip 自己的实现相当。
pub fn derive_key(password: &str, cycles: u32, salt: &[u8]) -> [u8; 32] {
    let pw: Vec<u8> = password.encode_utf16().flat_map(|u| u.to_le_bytes()).collect();
    if cycles == 0x3F {
        let mut raw = [0u8; 32];
        for (d, s) in raw.iter_mut().zip(salt.iter().chain(pw.iter())) {
            *d = *s;
        }
        return raw;
    }
    let unit = salt.len() + pw.len() + 8;
    let rounds = 1u64 << cycles;
    let per_batch = ((1usize << 16) / unit).max(1);
    let mut buf = vec![0u8; per_batch * unit];
    for j in 0..per_batch {
        buf[j * unit..j * unit + salt.len()].copy_from_slice(salt);
        buf[j * unit + salt.len()..j * unit + salt.len() + pw.len()].copy_from_slice(&pw);
    }
    let mut sha = Sha256::new();
    let mut done = 0u64;
    while done < rounds {
        let count = per_batch.min((rounds - done) as usize);
        for j in 0..count {
            let at = j * unit + unit - 8;
            buf[at..at + 8].copy_from_slice(&(done + j as u64).to_le_bytes());
        }
        sha.update(&buf[..count * unit]);
        done += count as u64;
    }
    sha.finalize().into()
}

/// 7z 的密钥缓存：同一个密码、同样的盐和轮数，密钥永远一样。算过的存在内存和数据文件夹里，以后直接用。
/// 文件格式与 C# 版相同（data/7z-keys.txt）。
pub struct KeyCache {
    keys: RwLock<HashMap<String, [u8; 32]>>,
    unsaved: Mutex<Vec<String>>,
    file: Mutex<Option<PathBuf>>,
}

pub static KEY_CACHE: LazyLock<KeyCache> =
    LazyLock::new(|| KeyCache { keys: RwLock::new(HashMap::new()), unsaved: Mutex::new(Vec::new()), file: Mutex::new(None) });

impl KeyCache {
    /// 密钥保存在这个文件；读入已有的密钥。
    pub fn use_file(&self, path: &Path) {
        *self.file.lock().unwrap() = Some(path.to_path_buf());
        let Ok(text) = fs::read_to_string(path) else { return };
        let mut keys = self.keys.write().unwrap();
        for line in text.lines() {
            let Some((id, key)) = line.split_once('\t') else { continue };
            let Ok(id) = base64::engine::general_purpose::STANDARD.decode(id) else { continue };
            let Ok(id) = String::from_utf8(id) else { continue };
            let Ok(key) = hex::decode(key.trim()) else { continue };
            if let Ok(key) = <[u8; 32]>::try_from(key) {
                keys.entry(id).or_insert(key);
            }
        }
    }

    pub fn len(&self) -> usize {
        self.keys.read().unwrap().len()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    fn id(password: &str, cycles: u32, salt: &[u8]) -> String {
        format!("{cycles}:{}:{password}", hex::encode_upper(salt))
    }

    pub fn contains(&self, password: &str, cycles: u32, salt: &[u8]) -> bool {
        self.keys.read().unwrap().contains_key(&Self::id(password, cycles, salt))
    }

    pub fn get_key(&self, password: &str, cycles: u32, salt: &[u8]) -> [u8; 32] {
        let id = Self::id(password, cycles, salt);
        if let Some(k) = self.keys.read().unwrap().get(&id) {
            return *k;
        }
        let key = derive_key(password, cycles, salt);
        if self.keys.write().unwrap().insert(id.clone(), key).is_none() {
            self.unsaved.lock().unwrap().push(id);
        }
        key
    }

    /// 把新算出的密钥追加到文件。
    pub fn save(&self) {
        let Some(file) = self.file.lock().unwrap().clone() else { return };
        let ids: Vec<String> = std::mem::take(&mut *self.unsaved.lock().unwrap());
        if ids.is_empty() {
            return;
        }
        let keys = self.keys.read().unwrap();
        let mut text = String::new();
        for id in ids {
            if let Some(k) = keys.get(&id) {
                text.push_str(&base64::engine::general_purpose::STANDARD.encode(id.as_bytes()));
                text.push('\t');
                text.push_str(&hex::encode_upper(k));
                text.push('\n');
            }
        }
        if let Some(dir) = file.parent() {
            let _ = fs::create_dir_all(dir);
        }
        if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(&file) {
            let _ = f.write_all(text.as_bytes());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn derive_matches_known_value() {
        // 少量轮数时与直接计算一致
        let k = derive_key("ab", 1, &[]);
        let mut sha = Sha256::new();
        for i in 0u64..2 {
            sha.update([b'a', 0, b'b', 0]);
            sha.update(i.to_le_bytes());
        }
        let expect: [u8; 32] = sha.finalize().into();
        assert_eq!(k, expect);
    }
}
