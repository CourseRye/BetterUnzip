//! 需要 7z.dll 的测试，只在 Windows 上运行。测试用的压缩包由仓库里的 7-Zip/7z.exe 生成；
//! 程序本身只用 7z.dll，7z.exe 在这里只是造数据和对照。

#![cfg(windows)]

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::atomic::AtomicBool;
use std::sync::mpsc::{channel, Receiver};
use std::sync::Arc;
use std::time::{Duration, Instant};

use bu_core::collector;
use bu_core::engine::{Engine, Event, RunSummary, TaskSource};
use bu_core::history::HistoryStore;
use bu_core::keys::{derive_key, KeyProbe};
use bu_core::layout::{self, LayoutMode};
use bu_core::models::{ArchiveItem, ArchiveMode, ResultKind, FAKE_PASSWORD, TEMP_FOLDER_PREFIX};
use bu_core::passwords::PasswordStore;
use bu_core::settings::{AppSettings, SettingsStore};
use bu_core::sevenzip::{NoSink, SevenZip, Sink};
use bu_core::single_instance::SingleInstance;
use bu_core::watcher::FolderWatcher;
use bu_core::zipenc;

fn repo() -> PathBuf {
    let mut d = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    while !d.join("test-assets").is_dir() {
        assert!(d.pop(), "找不到仓库根目录");
    }
    d
}

fn dll() -> PathBuf {
    repo().join("7-Zip").join("7z.dll")
}

fn exe() -> PathBuf {
    repo().join("7-Zip").join("7z.exe")
}

fn sz() -> SevenZip {
    SevenZip::load(&dll()).expect("无法加载 7z.dll")
}

struct Ctx {
    work: PathBuf,
}

impl Ctx {
    fn new(name: &str) -> Ctx {
        let work = std::env::temp_dir().join("bu-tests").join(format!("{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&work);
        fs::create_dir_all(&work).unwrap();
        Ctx { work }
    }

    fn out(&self, rel: &str) -> PathBuf {
        self.work.join(rel)
    }

    fn write(&self, rel: &str, content: &[u8]) -> PathBuf {
        let p = self.out(rel);
        fs::create_dir_all(p.parent().unwrap()).unwrap();
        fs::write(&p, content).unwrap();
        p
    }

    fn copy_asset(&self, name: &str, sub: Option<&str>) -> PathBuf {
        let dir = match sub {
            Some(s) => self.out(s),
            None => self.work.clone(),
        };
        fs::create_dir_all(&dir).unwrap();
        let dest = dir.join(name);
        fs::copy(repo().join("test-assets").join(name), &dest).unwrap();
        dest
    }

    fn no_temp_left(&self) {
        let left = fs::read_dir(&self.work).unwrap().flatten().any(|e| e.file_name().to_string_lossy().starts_with(TEMP_FOLDER_PREFIX));
        assert!(!left, "临时文件夹应删除");
    }
}

/// 用 7z.exe 生成测试压缩包。
fn make(archive: &Path, inputs: &[&Path], password: Option<&str>, opts: &[&str]) -> PathBuf {
    let mut cmd = Command::new(exe());
    cmd.arg("a").arg("-y");
    cmd.args(opts);
    if let Some(pw) = password {
        cmd.arg(format!("-p{pw}"));
    }
    cmd.arg("--").arg(archive);
    cmd.args(inputs);
    let out = cmd.output().unwrap();
    assert!(out.status.success(), "创建压缩包失败：{}{}", String::from_utf8_lossy(&out.stdout), String::from_utf8_lossy(&out.stderr));
    archive.to_path_buf()
}

/// 用 7z.exe 解压，作为对照。
fn extract_with_exe(archive: &Path, password: &str, out: &Path, rules: &[&str]) {
    let mut cmd = Command::new(exe());
    cmd.arg("x").arg("-y").arg("-aou").arg(format!("-p{password}")).arg(format!("-o{}", out.display()));
    for r in rules {
        cmd.arg(format!("-xr!{r}"));
    }
    cmd.arg("--").arg(archive);
    let o = cmd.output().unwrap();
    assert!(o.status.success(), "7z.exe 解压失败：{}", String::from_utf8_lossy(&o.stdout));
}

fn wrong(prefix: &str, n: usize) -> Vec<String> {
    (0..n).map(|i| format!("{prefix}{i}")).collect()
}

fn random_bytes(n: usize, seed: u64) -> Vec<u8> {
    let mut x = seed.wrapping_mul(0x9E37_79B9_7F4A_7C15) | 1;
    (0..n)
        .map(|_| {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            x as u8
        })
        .collect()
}

/// 结构正确的 mp4：ftyp 加一段 n 字节的 mdat。
fn fake_mp4(n: usize) -> Vec<u8> {
    let mut v = b"\0\0\0\x18ftypisom\0\0\x02\0isomiso2".to_vec();
    v.extend_from_slice(&(n as u32 + 8).to_be_bytes());
    v.extend_from_slice(b"mdat");
    v.extend(random_bytes(n, 5));
    v
}

struct Env {
    settings: Arc<SettingsStore>,
    passwords: Arc<PasswordStore>,
    history: Arc<HistoryStore>,
    engine: Engine,
    rx: Receiver<Event>,
}

fn env(ctx: &Ctx, configure: impl FnOnce(&mut AppSettings)) -> Env {
    let data = ctx.out("_data");
    let settings = Arc::new(SettingsStore::new(&data.join("settings.json")));
    settings.update(configure);
    let passwords = Arc::new(PasswordStore::new(&data.join("passwords.json"), &data.join("backup")));
    let history = Arc::new(HistoryStore::new(&data.join("history.jsonl")));
    let (tx, rx) = channel();
    let engine = Engine::new(settings.clone(), passwords.clone(), history.clone(), &dll(), move |e| {
        let _ = tx.send(e);
    });
    Env { settings, passwords, history, engine, rx }
}

/// 等一轮结束；on_event 可以在中途对引擎做操作（例如停止）。
fn wait(e: &Env, mut on_event: impl FnMut(&Event, &Engine)) -> (RunSummary, Vec<ArchiveItem>) {
    let mut items = Vec::new();
    let deadline = Instant::now() + Duration::from_secs(180);
    loop {
        let left = deadline.saturating_duration_since(Instant::now());
        let ev = e.rx.recv_timeout(left).expect("任务超时");
        on_event(&ev, &e.engine);
        match ev {
            Event::ItemFinished(item, _) => items.push(*item),
            Event::RunFinished(s) => return (s, items),
            Event::Error(msg) => panic!("引擎出错：{msg}"),
            _ => {}
        }
    }
}

fn run(e: &Env, paths: &[PathBuf], mode: ArchiveMode) -> (RunSummary, Vec<ArchiveItem>) {
    e.engine.enqueue(paths.to_vec(), TaskSource::User, mode);
    wait(e, |_, _| {})
}

fn find(path: &Path, candidates: &[String]) -> bu_core::models::ArchiveResult {
    sz().find_password(&[path.to_path_buf()], candidates, &Arc::new(AtomicBool::new(false)), &NoSink)
}

fn extract(files: &[PathBuf], password: &str, out: &Path, rules: &[String]) -> (bu_core::models::ArchiveResult, Vec<PathBuf>) {
    let sink: Arc<dyn Sink> = Arc::new(NoSink);
    sz().extract(files, password, out, rules, None, Arc::new(AtomicBool::new(false)), sink)
}

/// 文件夹里全部文件和内容的清单，用来比较两次解压的结果。
fn listing(root: &Path) -> String {
    let mut lines: Vec<String> = Vec::new();
    let mut stack = vec![root.to_path_buf()];
    while let Some(d) = stack.pop() {
        for e in fs::read_dir(&d).unwrap().flatten() {
            let rel = e.path().strip_prefix(root).unwrap().to_string_lossy().replace('\\', "/");
            if e.file_type().unwrap().is_dir() {
                lines.push(format!("{rel}/"));
                stack.push(e.path());
            } else {
                let data = fs::read(e.path()).unwrap();
                let meta = e.metadata().unwrap();
                let mtime = meta.modified().unwrap().duration_since(std::time::UNIX_EPOCH).unwrap().as_secs();
                lines.push(format!("{rel} {} {:x} {mtime}{}", data.len(), crc32(&data), if meta.permissions().readonly() { " 只读" } else { "" }));
            }
        }
    }
    lines.sort();
    lines.join("\n")
}

fn crc32(data: &[u8]) -> u32 {
    let mut crc = 0xFFFF_FFFFu32;
    for &b in data {
        crc ^= b as u32;
        for _ in 0..8 {
            crc = if crc & 1 != 0 { 0xEDB8_8320 ^ (crc >> 1) } else { crc >> 1 };
        }
    }
    !crc
}

// ---------- zip 文件名编码 ----------

#[test]
fn zip_encoding() {
    let f = |n: &str| zipenc::detect(&PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/zipenc").join(n));
    assert_eq!(f("gbk.zip"), Some(936));
    assert_eq!(f("sjis.zip"), Some(932));
    assert_eq!(f("utf8noflag.zip"), Some(65001));
    assert_eq!(f("utf8flag.zip"), None);
    assert_eq!(f("ascii.zip"), None);
}

#[test]
fn zip_encoding_extracts_correct_names() {
    let c = Ctx::new("zipenc");
    let src = c.out("sjis.zip");
    fs::copy(PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/zipenc/sjis.zip"), &src).unwrap();
    let e = env(&c, |_| {});
    let (s, items) = run(&e, &[src], ArchiveMode::Extract);
    assert_eq!(s.success, 1, "{:?}", items.first().map(|i| &i.result));
    assert!(c.out("sjis/テスト画像です.txt").is_file(), "日文文件名应正确");
    assert!(c.out("sjis/フォルダ/ファイル名.jpg").is_file(), "日文路径应正确");
}

// ---------- 找密码 ----------

#[test]
fn password_from_book() {
    let c = Ctx::new("book");
    let file = c.copy_asset("解压密码123 从文件名中读取密码.7z", None);
    let e = env(&c, |_| {});
    e.passwords.add(&["x".into(), "123".into()]);
    let (s, items) = run(&e, &[file], ArchiveMode::Test);
    assert_eq!(s.success, 1);
    assert_eq!(items[0].result.password.as_deref(), Some("123"));
    assert_eq!(e.passwords.entries().iter().find(|p| p.password == "123").unwrap().use_count, 1, "使用次数应加一");
}

#[test]
fn wrong_password_without_source() {
    let c = Ctx::new("wrongpw");
    let file = c.copy_asset("解压密码123 从文件名中读取密码.7z", None);
    let e = env(&c, |_| {});
    e.passwords.add(&["x1".into(), "x2".into(), "x3".into()]);
    let (_, items) = run(&e, &[file.clone()], ArchiveMode::Extract);
    assert_eq!(items[0].result.kind, ResultKind::WrongPassword);
    assert!(file.is_file() && !items[0].source_recycled, "失败时压缩包保持不动");
}

/// 几种常见的加密压缩包，正确密码排在候选的最后。
fn encrypted_set(c: &Ctx) -> Vec<(&'static str, PathBuf, Option<&'static str>)> {
    let small = c.write("src/small.txt", b"small");
    let big = c.write("src/big.txt", &vec![b'b'; 200_000]);
    let both: [&Path; 2] = [&small, &big];
    let mut set = vec![
        ("7z 文件名加密", make(&c.out("he.7z"), &both, Some("pw 7z"), &["-mhe=on"]), Some("pw 7z")),
        ("7z 文件名不加密", make(&c.out("plain.7z"), &both, Some("pw7"), &[]), Some("pw7")),
        ("zip ZipCrypto", make(&c.out("zc.zip"), &both, Some("zcPW"), &["-tzip"]), Some("zcPW")),
        ("zip AES-256", make(&c.out("aes.zip"), &both, Some("aesPW"), &["-tzip", "-mem=AES256"]), Some("aesPW")),
        ("zip 无密码", make(&c.out("none.zip"), &[&small], None, &["-tzip"]), None),
    ];
    // 旧版只测最小的文件：最小文件没加密时会误报为“无密码”
    let mixed = c.out("mixed.zip");
    make(&mixed, &[&small], None, &["-tzip"]);
    make(&mixed, &[&big], Some("mixPW"), &["-tzip"]);
    set.push(("zip 部分加密", mixed, Some("mixPW")));
    set
}

#[test]
fn finds_password_in_common_formats() {
    let c = Ctx::new("formats");
    let candidates = wrong("wrong", 20);
    for (name, path, password) in encrypted_set(&c) {
        let mut list = candidates.clone();
        if let Some(p) = password {
            list.push(p.to_string());
        }
        let r = find(&path, &list);
        assert!(r.is_success(), "{name}：{r:?}");
        assert_eq!(r.password.as_deref(), Some(password.unwrap_or(FAKE_PASSWORD)), "{name} 应找到正确密码");
        if password.is_some() {
            assert_eq!(find(&path, &candidates).kind, ResultKind::WrongPassword, "{name} 没有正确密码时");
        }
    }
}

#[test]
fn special_character_password_and_file_name() {
    let c = Ctx::new("special");
    // 程序把密码直接交给 7z.dll，不经过命令行；造数据的 7z.exe 命令行传不了双引号，这里不用
    let pw = "a'b c%PATH%&^|<>";
    let src = c.write("src/x.txt", b"hello");
    let archive = make(&c.out("special.7z"), &[&src], Some(pw), &["-mhe=on"]);
    let odd = make(&c.out("100%PATH% & ^ (1).7z"), &[&src], None, &[]);
    let e = env(&c, |_| {});
    e.passwords.add(&["other".into(), pw.into()]);
    let (_, items) = run(&e, &[archive, odd], ArchiveMode::Extract);
    assert_eq!(items[0].result.password.as_deref(), Some(pw), "{:?}", items[0].result);
    assert!(c.out("special/x.txt").is_file(), "应解压到同名文件夹");
    assert!(c.out("100%PATH% & ^ (1)/x.txt").is_file(), "同名文件夹应保留原名");
}

#[test]
fn key_filter_never_drops_right_password() {
    let c = Ctx::new("keys");
    let small = c.write("src/small.txt", b"small");
    let big = c.write("src/big.txt", &vec![b'b'; 200_000]);
    let both: [&Path; 2] = [&small, &big];
    let cases = [
        ("文件名加密 LZMA2", make(&c.out("k1.7z"), &both, Some("kpw1"), &["-mhe=on"]), "kpw1"),
        ("文件名不加密 LZMA2", make(&c.out("k2.7z"), &both, Some("kpw2"), &[]), "kpw2"),
        ("文件名不加密 LZMA", make(&c.out("k3.7z"), &both, Some("密码 3"), &["-m0=LZMA"]), "密码 3"),
        ("头部不压缩", make(&c.out("k4.7z"), &both, Some("kpw4"), &["-mhc=off"]), "kpw4"),
        ("文件名加密 LZMA", make(&c.out("k5.7z"), &both, Some("kpw5"), &["-mhe=on", "-m0=LZMA"]), "kpw5"),
        ("单个文件文件名加密", make(&c.out("k6.7z"), &[&small], Some("kpw6"), &["-mhe=on"]), "kpw6"),
        ("单个大文件文件名加密", make(&c.out("k7.7z"), &[&big], Some("kpw7"), &["-mhe=on"]), "kpw7"),
    ];
    for (name, path, password) in cases {
        let probe = KeyProbe::read(&mut fs::File::open(&path).unwrap()).unwrap_or_else(|| panic!("{name} 应能读出加密参数"));
        assert!(probe.may_match(&derive_key(password, probe.cycles, &probe.salt)), "{name} 正确密码必须通过预检");
        let passed = wrong("w", 300).iter().filter(|w| probe.may_match(&derive_key(w, probe.cycles, &probe.salt))).count();
        println!("INFO {name}：300 个错误密码有 {passed} 个通过预检");
        assert!(passed <= 12, "{name} 预检应排除绝大多数错误密码，实际通过 {passed} 个");
    }
    let plain = make(&c.out("none.7z"), &[&small], None, &[]);
    assert!(KeyProbe::read(&mut fs::File::open(plain).unwrap()).is_none(), "没加密的 7z 不需要预检");
}

#[test]
fn key_cache_makes_repeat_fast() {
    let c = Ctx::new("keycache");
    let file = c.write("src/c.txt", &vec![b'c'; 50_000]);
    let he = make(&c.out("cache-he.7z"), &[&file], Some("cachePW"), &["-mhe=on"]);
    let plain = make(&c.out("cache-plain.7z"), &[&file], Some("cachePW"), &[]);
    let mut list = wrong("cache", 300);
    list.push("cachePW".into());
    for path in [&he, &plain] {
        let t = Instant::now();
        let first = find(path, &list);
        let first_ms = t.elapsed().as_millis();
        let t = Instant::now();
        let again = find(path, &list);
        let again_ms = t.elapsed().as_millis();
        assert_eq!(first.password.as_deref(), Some("cachePW"));
        assert_eq!(again.password.as_deref(), Some("cachePW"));
        println!("PERF 7z {}，301 个密码：首次 {first_ms} ms，密钥已缓存 {again_ms} ms", path.file_name().unwrap().to_string_lossy());
        assert!(again_ms * 5 < first_ms || again_ms < 300, "缓存后应明显更快：首次 {first_ms} ms，再次 {again_ms} ms");
    }
    let other = make(&c.out("cache-other.7z"), &[&file], Some("cachePW"), &["-mhe=on"]);
    let t = Instant::now();
    assert_eq!(find(&other, &list).password.as_deref(), Some("cachePW"));
    println!("PERF 7z 另一个压缩包用同一批密码：{} ms", t.elapsed().as_millis());
}

// ---------- 分卷、解压 ----------

fn volumes_of(dir: &Path, prefix: &str) -> Vec<PathBuf> {
    let mut v: Vec<PathBuf> = fs::read_dir(dir)
        .unwrap()
        .flatten()
        .map(|e| e.path())
        .filter(|p| p.file_name().unwrap().to_string_lossy().starts_with(prefix))
        .collect();
    v.sort();
    v
}

#[test]
fn volumes_find_and_extract() {
    let c = Ctx::new("volumes");
    let bytes = random_bytes(400_000, 3);
    let big = c.write("src/vol.bin", &bytes);
    make(&c.out("v7.7z"), &[&big], Some("v7pw"), &["-v100k"]);
    make(&c.out("v7he.7z"), &[&big], Some("v7he"), &["-mhe=on", "-v100k"]);
    make(&c.out("vz.zip"), &[&big], Some("vzpw"), &["-tzip", "-mem=AES256", "-v100k"]);
    let sets = [("7z 分卷", "v7.7z.", "v7pw"), ("7z 分卷文件名加密", "v7he.7z.", "v7he"), ("zip 分卷", "vz.zip.", "vzpw")];
    for (name, prefix, password) in sets {
        let files = volumes_of(&c.work, prefix);
        assert!(files.len() >= 3, "{name} 应有多个分卷");
        let mut list = wrong("v", 200);
        list.push(password.into());
        let t = Instant::now();
        let r = sz().find_password(&files, &list, &Arc::new(AtomicBool::new(false)), &NoSink);
        println!("PERF {name}，201 个密码：{} ms", t.elapsed().as_millis());
        assert_eq!(r.password.as_deref(), Some(password), "{name}：{r:?}");
        let out = c.out(&format!("x-{prefix}"));
        let (ex, _) = extract(&files, password, &out, &[]);
        assert!(ex.is_success(), "{name} 解压：{ex:?}");
        assert_eq!(fs::read(out.join("vol.bin")).unwrap(), bytes, "{name} 解出的内容应一致");
    }
}

#[test]
fn volumes_group_and_delete() {
    let c = Ctx::new("volgroup");
    let big = c.write("src/big.bin", &random_bytes(300_000, 1));
    make(&c.out("vol.7z"), &[&big], Some("vpw"), &["-v100k"]);
    let vols = volumes_of(&c.work, "vol.7z.");
    assert!(vols.len() >= 3);
    let e = env(&c, |_| {});
    e.passwords.add(&["vpw".into()]);
    // 只拖入中间一个分卷，也应找到整组并处理
    let (s, items) = run(&e, &[vols[1].clone()], ArchiveMode::Extract);
    assert_eq!(items.len(), 1, "分卷应合并为一个任务");
    assert!(items[0].result.is_success(), "{:?}", items[0].result);
    assert_eq!(items[0].members.len(), vols.len());
    assert!(c.out("vol/big.bin").is_file());
    assert!(volumes_of(&c.work, "vol.7z.").is_empty(), "成功后所有分卷都应移到回收站");
    assert!(items[0].source_recycled);
    assert_eq!(s.success, 1);
}

#[test]
fn missing_volume() {
    let c = Ctx::new("missing");
    let big = c.write("src/big.bin", &random_bytes(300_000, 2));
    make(&c.out("mv.7z"), &[&big], None, &["-v100k"]);
    fs::remove_file(c.out("mv.7z.002")).unwrap();
    let e = env(&c, |_| {});
    let (_, items) = run(&e, &[c.out("mv.7z.001")], ArchiveMode::Extract);
    assert!(!items[0].result.is_success(), "缺少分卷不应成功");
    c.no_temp_left();
}

/// 同一个压缩包，7z.dll 和 7z.exe 解出的文件应完全一样，包括修改时间和只读属性。
#[test]
fn extract_matches_exe() {
    let c = Ctx::new("matches");
    let a = c.write("tree/a.txt", b"a");
    c.write("tree/子目录/中文 文件.txt", "中文内容".as_bytes());
    c.write("tree/子目录/深/b.url", b"[InternetShortcut]");
    c.write("tree/子目录/深/c.bin", &vec![b'x'; 300_000]);
    fs::create_dir_all(c.out("tree/空目录")).unwrap();
    fs::File::options().write(true).open(&a).unwrap().set_modified(std::time::UNIX_EPOCH + Duration::from_secs(1_577_934_246)).unwrap();
    let ro = c.out("tree/子目录/中文 文件.txt");
    let mut perm = fs::metadata(&ro).unwrap().permissions();
    perm.set_readonly(true);
    fs::set_permissions(&ro, perm).unwrap();
    let tree = c.out("tree");
    let cases: Vec<(&str, PathBuf, &str, Vec<&str>)> = vec![
        ("7z 文件名加密", make(&c.out("e1.7z"), &[&tree], Some("e1"), &["-mhe=on"]), "e1", vec![]),
        ("zip AES", make(&c.out("e2.zip"), &[&tree], Some("e2"), &["-tzip", "-mem=AES256"]), "e2", vec![]),
        ("zip 无密码 + 过滤", make(&c.out("e3.zip"), &[&tree], None, &["-tzip"]), FAKE_PASSWORD, vec!["*.url", "深"]),
        ("7z 过滤", make(&c.out("e4.7z"), &[&tree], Some("e4"), &[]), "e4", vec!["*.URL"]),
        ("tar", make(&c.out("e5.tar"), &[&tree], None, &["-ttar"]), FAKE_PASSWORD, vec![]),
    ];
    for (i, (name, path, password, rules)) in cases.iter().enumerate() {
        let via_dll = c.out(&format!("dll-{i}"));
        let via_exe = c.out(&format!("exe-{i}"));
        let rules_owned: Vec<String> = rules.iter().map(|r| r.to_string()).collect();
        let (r, _) = extract(std::slice::from_ref(path), password, &via_dll, &rules_owned);
        assert!(r.is_success(), "{name} 7z.dll：{r:?}");
        extract_with_exe(path, password, &via_exe, rules);
        assert_eq!(listing(&via_exe), listing(&via_dll), "{name} 文件、内容、时间和属性");
    }
    // 错误密码：报告为密码错误
    let (bad, _) = extract(std::slice::from_ref(&cases[1].1), "wrong", &c.out("bad"), &[]);
    assert_eq!(bad.kind, ResultKind::WrongPassword);
}

/// 解压时顺便认出的压缩包，必须和解压后逐个文件检查的结果完全一样。
#[test]
fn nested_archives_match_scan() {
    let c = Ctx::new("nested");
    let x = c.write("n/src/x.txt", b"x");
    fs::create_dir_all(c.out("n/tree/sub")).unwrap();
    make(&c.out("n/tree/a.zip"), &[&x], None, &["-tzip"]);
    make(&c.out("n/tree/sub/b.7z"), &[&x], None, &[]);
    fs::rename(c.out("n/tree/sub/b.7z"), c.out("n/tree/sub/改过名.abc")).unwrap();
    make(&c.out("n/tree/sub/doc.zip"), &[&x], None, &["-tzip"]);
    fs::rename(c.out("n/tree/sub/doc.zip"), c.out("n/tree/sub/doc.docx")).unwrap();
    make(&c.out("n/tree/v.7z"), &[&x], None, &["-v1k"]);
    c.write("n/tree/plain.txt", b"plain");
    c.write("n/tree/empty.bin", b"");
    c.write("n/tree/普通视频.mp4", &fake_mp4(20_000));
    let mut hidden = fake_mp4(20_000);
    hidden.extend(fs::read(c.out("n/tree/a.zip")).unwrap());
    c.write("n/tree/带压缩包.mp4", &hidden);
    let outer = make(&c.out("n/outer.7z"), &[&c.out("n/tree")], None, &[]);
    for mode in [LayoutMode::Tidy, LayoutMode::Flatten] {
        let temp = c.out(&format!("n/temp-{mode:?}"));
        let (r, nested) = extract(&[outer.clone()], FAKE_PASSWORD, &temp, &[]);
        assert!(r.is_success(), "{r:?}");
        let (dest, moved) = layout::place(&temp, &c.out(&format!("n/final-{mode:?}")), "outer", mode, &nested).unwrap();
        let rel = |p: &PathBuf| p.strip_prefix(&dest).unwrap().to_string_lossy().to_string();
        let mut scanned: Vec<String> = bu_core::fileops::walk_files(&dest).iter().filter(|p| collector::is_archive(p)).map(rel).collect();
        let mut found: Vec<String> = moved.iter().map(rel).collect();
        scanned.sort();
        found.sort();
        assert_eq!(scanned, found, "{mode:?} 认出的压缩包");
        assert!(found.iter().any(|f| f.ends_with("改过名.abc")) && found.iter().any(|f| f.ends_with("带压缩包.mp4")) && !found.iter().any(|f| f.ends_with(".docx")), "{found:?}");
        assert!(moved.iter().all(|p| p.is_file()), "移动后的路径应存在");
    }
}

#[test]
fn extract_stop_is_fast() {
    let c = Ctx::new("stop");
    let src = c.write("src/huge.bin", &random_bytes(30_000_000, 4));
    let path = make(&c.out("huge.7z"), &[&src], None, &["-mx1"]);
    struct StopAt(Arc<AtomicBool>);
    impl Sink for StopAt {
        fn extract_progress(&self, p: u32) {
            if p >= 1 {
                self.0.store(true, std::sync::atomic::Ordering::SeqCst);
            }
        }
    }
    let stop = Arc::new(AtomicBool::new(false));
    let t = Instant::now();
    let (r, _) = sz().extract(&[path], FAKE_PASSWORD, &c.out("huge-out"), &[], None, stop.clone(), Arc::new(StopAt(stop.clone())));
    assert_eq!(r.kind, ResultKind::UserStopped);
    assert!(t.elapsed() < Duration::from_secs(5), "停止应很快生效，实际 {:?}", t.elapsed());
}

// ---------- 整理方式 ----------

#[test]
fn tidy_layouts() {
    let c = Ctx::new("tidy");
    let files = [
        c.copy_asset("智能解压测试（单文件）.zip", None),
        c.copy_asset("解散文件夹测试（移动到顶层目录）.zip", None),
        c.copy_asset("智能解压测试（双目录）.zip", None),
        c.copy_asset("直接解压测试（双目录）.zip", None),
        c.copy_asset("解压到同名目录测试（单文件不同名）.zip", None),
    ];
    let a = c.write("src/a.txt", b"a");
    let b = c.write("src/b.txt", b"b");
    let multi = make(&c.out("多项.7z"), &[&a, &b], None, &[]);
    fs::create_dir_all(c.out("解压到同名目录测试（单文件不同名）")).unwrap();
    let e = env(&c, |_| {});
    let mut all = files.to_vec();
    all.push(multi);
    let (_, items) = run(&e, &all, ArchiveMode::Extract);
    assert!(items.iter().all(|i| i.result.is_success()), "{:?}", items.iter().map(|i| &i.result).collect::<Vec<_>>());
    assert!(c.out("智能解压测试（单文件）/智能解压单文件测试成功.txt").is_file(), "单个文件也放进同名文件夹，去掉中间的空壳");
    let dest = c.out("解散文件夹测试（移动到顶层目录）");
    assert!(dest.join("新建文本文档.txt").is_file() && dest.join("新建文本文档 (2).txt").is_file(), "资料/外层/中间/{{x,y}} 应变成 资料/{{x,y}}");
    assert!(!fs::read_dir(&dest).unwrap().flatten().any(|e| e.path().is_dir()), "不应留下空壳文件夹");
    assert!(c.out("智能解压测试（双目录）/层级2/新建文本文档.txt").is_file(), "第一层有多个项目时保留其下的结构");
    assert!(c.out("智能解压测试（双目录）/层级2-2").is_dir(), "空文件夹也是原有结构的一部分");
    assert!(c.out("直接解压测试（双目录）/直接解压测试双目录成功1/新建文本文档.txt").is_file());
    assert!(c.out("直接解压测试（双目录）/直接解压测试双目录成功2").is_dir());
    assert!(c.out("解压到同名目录测试（单文件不同名） (1)").is_dir(), "已存在同名文件夹时应编号");
    assert!(c.out("多项/a.txt").is_file() && c.out("多项/b.txt").is_file());
    c.no_temp_left();
}

#[test]
fn flatten_layouts() {
    let c = Ctx::new("flatten");
    let file = c.copy_asset("解散文件夹测试（移动文件）.zip", None);
    let one = c.write("src/一/同名.txt", b"1");
    let two = c.write("src/二/同名.txt", b"2");
    let dup = make(&c.out("重名.7z"), &[one.parent().unwrap(), two.parent().unwrap()], None, &[]);
    let e = env(&c, |s| s.layout = LayoutMode::Flatten);
    let (_, items) = run(&e, &[file, dup], ArchiveMode::Extract);
    let first = items.iter().find(|i| i.file_path.ends_with("解散文件夹测试（移动文件）.zip")).unwrap();
    let dest = first.extract_path.clone().unwrap();
    assert_eq!(dest, c.out("解散文件夹测试（移动文件）"));
    let entries: Vec<PathBuf> = fs::read_dir(&dest).unwrap().flatten().map(|e| e.path()).collect();
    assert!(entries.iter().all(|p| p.is_file()), "不应再有子文件夹");
    assert_eq!(entries.len(), 3, "文件应全部平铺");
    assert_eq!(fs::read_dir(c.out("重名")).unwrap().count(), 2, "重名文件都应保留");
    c.no_temp_left();
}

#[test]
fn filter_rules() {
    let c = Ctx::new("filter");
    let file = c.copy_asset("文件过滤测试.zip", None);
    let e = env(&c, |s| {
        s.filter_enabled = true;
        s.filter_rules = vec!["*.xls*".into()];
    });
    let (_, items) = run(&e, &[file], ArchiveMode::Extract);
    let files = bu_core::fileops::walk_files(items[0].extract_path.as_ref().unwrap());
    assert!(!files.is_empty() && !files.iter().any(|f| f.to_string_lossy().contains(".xls")), "{files:?}");
}

#[test]
fn recursive_and_tar_gz() {
    let c = Ctx::new("recursive");
    let file = c.copy_asset("递归解压测试.zip", None);
    let e = env(&c, |_| {});
    let (s, items) = run(&e, &[file], ArchiveMode::Extract);
    assert!(items.len() >= 2, "应递归处理嵌套压缩包，实际 {} 个", items.len());
    assert!(items.iter().all(|i| i.result.is_success()));
    assert_eq!(s.success, items.len());

    // 以前交给 7z.exe 的格式：tar.gz 先解出 tar，再继续解出里面的文件
    let x = c.write("tgz/src/内容.txt", b"tgz");
    let tar = make(&c.out("tgz/包.tar"), &[&x], None, &["-ttar"]);
    let gz = make(&c.out("tgz/包.tar.gz"), &[&tar], None, &["-tgzip"]);
    fs::remove_file(&tar).unwrap();
    let (s, items) = run(&e, &[gz], ArchiveMode::Extract);
    assert_eq!(s.success, 1, "tar.gz 一步解完：{:?}", items.iter().map(|i| (&i.file_path, &i.result)).collect::<Vec<_>>());
    let found = bu_core::fileops::walk_files(&c.out("tgz")).iter().any(|p| p.file_name().unwrap() == "内容.txt" && !p.starts_with(c.out("tgz/src")));
    assert!(found, "tar.gz 里的文件应解出来");
    assert!(c.out("tgz/包/内容.txt").is_file(), "不应变成 包/包/内容.txt");
}

/// 压缩包套压缩包：里层解压后不留下只套了一层又一层的空壳文件夹。
#[test]
fn nested_archives_leave_no_shells() {
    let c = Ctx::new("shells");
    let a = c.write("s/a.pdf", b"a");
    let b = c.write("s/b.pdf", b"b");
    let x2 = make(&c.out("s/X2.7z"), &[&a, &b], None, &[]);
    fs::create_dir_all(c.out("s/壳/再一层")).unwrap();
    fs::rename(&x2, c.out("s/壳/再一层/X2.7z")).unwrap();
    let x1 = make(&c.out("s/X1.zip"), &[&c.out("s/壳")], None, &["-tzip"]);
    let x = make(&c.out("X.zip"), &[&x1], None, &["-tzip"]);
    // 里面有两个压缩包：各自放进同名文件夹
    let two = make(&c.out("两个.zip"), &[&x1, &a], None, &["-tzip"]);
    for layout in [LayoutMode::Tidy, LayoutMode::Flatten] {
        let dir = c.out(&format!("{layout:?}"));
        fs::create_dir_all(&dir).unwrap();
        let files: Vec<PathBuf> = [&x, &two].iter().map(|f| {
            let to = dir.join(f.file_name().unwrap());
            fs::copy(f, &to).unwrap();
            to
        }).collect();
        let e = env(&c, |s| s.layout = layout);
        let (_, items) = run(&e, &files, ArchiveMode::Extract);
        assert!(items.iter().all(|i| i.result.is_success()), "{:?}", items.iter().map(|i| (&i.file_path, &i.result)).collect::<Vec<_>>());
        let mut left: Vec<String> = bu_core::fileops::walk_files(&dir).iter().map(|p| p.strip_prefix(&dir).unwrap().to_string_lossy().replace('\\', "/")).collect();
        left.sort();
        assert_eq!(left, ["X/a.pdf", "X/b.pdf", "两个/X1/a.pdf", "两个/X1/b.pdf", "两个/a.pdf"], "{layout:?}");
        assert!(items.iter().all(|i| i.extract_path.as_ref().unwrap().is_dir()), "记录的解压位置都应存在");
    }
}

/// 性能基线：一个装着大量小文件、里面还套着一个压缩包的 zip。
#[test]
fn perf_many_small_files() {
    let c = Ctx::new("perf");
    let count = 10_000;
    let src = c.out("many");
    for i in 0..count {
        let p = src.join(format!("d{}", i % 50)).join(format!("f{i}.txt"));
        if i < 50 {
            fs::create_dir_all(p.parent().unwrap()).unwrap();
        }
        fs::write(&p, format!("small file {i}")).unwrap();
    }
    make(&c.out("inner.zip"), &[&src.join("d0")], None, &["-tzip", "-mx1"]);
    fs::rename(c.out("inner.zip"), src.join("inner.zip")).unwrap();
    let outer = make(&c.out("many.zip"), &[&src], None, &["-tzip", "-mx1"]);
    fs::remove_dir_all(&src).unwrap();

    let t = Instant::now();
    let (r, _) = extract(&[outer.clone()], FAKE_PASSWORD, &c.out("direct"), &[]);
    let direct = t.elapsed().as_millis();
    assert!(r.is_success(), "{r:?}");
    fs::remove_dir_all(c.out("direct")).unwrap();

    // 同一台机器上 7z.exe 的耗时作参照：CI 机器每次快慢不同，看比值才有意义
    let t = Instant::now();
    extract_with_exe(&outer, FAKE_PASSWORD, &c.out("exe"), &[]);
    let exe_ms = t.elapsed().as_millis();
    fs::remove_dir_all(c.out("exe")).unwrap();

    let e = env(&c, |_| {});
    let t = Instant::now();
    let (s, items) = run(&e, &[outer], ArchiveMode::Extract);
    let full = t.elapsed().as_millis();
    assert!(items.len() >= 2 && items.iter().all(|i| i.result.is_success()));
    println!("PERF {count} 个小文件：7z.exe 参照 {exe_ms} ms；7z.dll 直接解压 {direct} ms；完整流程（含整理、递归、回收站）{full} ms，共 {} 个压缩包", s.total());
}

// ---------- 扩展名不对的压缩包 ----------

#[test]
fn disguised_extensions() {
    let c = Ctx::new("disguise");
    let src = c.write("src/e.txt", b"e");
    let p = make(&c.out("p.7z"), &[&src], None, &[]);
    fs::rename(p, c.out("伪装.dll")).unwrap();
    let z = make(&c.out("z.zip"), &[&src], None, &["-tzip"]);
    fs::copy(&z, c.out("文档.docx")).unwrap();
    fs::rename(&z, c.out("资源.zip删除")).unwrap();
    fs::write(c.out("真的.dll"), [b'M', b'Z', 0, 0, 1, 2, 3]).unwrap();
    // 前面拼接了视频数据：文件开头不是压缩数据，不处理
    let v = make(&c.out("v.7z"), &[&src], None, &[]);
    let mut video = random_bytes(5000, 3);
    video.extend(fs::read(&v).unwrap());
    fs::write(c.out("视频.mp4"), video).unwrap();
    fs::remove_file(v).unwrap();
    fs::remove_dir_all(c.out("src")).unwrap();
    let e = env(&c, |_| {});
    let (_, items) = run(&e, &[c.work.clone()], ArchiveMode::Extract);
    assert!(c.out("伪装/e.txt").is_file(), "7z 数据的 dll 应直接解压");
    assert!(c.out("资源/e.txt").is_file(), "扩展名被改过的 zip 应直接解压");
    assert!(c.out("文档.docx").is_file() && c.out("真的.dll").is_file() && c.out("视频.mp4").is_file());
    assert_eq!(items.len(), 2, "{:?}", items.iter().map(|i| &i.file_path).collect::<Vec<_>>());
}

// ---------- 队列和停止 ----------

#[test]
fn queue_while_running() {
    let c = Ctx::new("queue");
    let a = c.copy_asset("测试模式 将密码写入文件名（无密码）.zip", Some("a"));
    let b = c.copy_asset("解压删除原文件测试.zip", Some("b"));
    let e = env(&c, |_| {});
    e.engine.enqueue(vec![a], TaskSource::User, ArchiveMode::Test);
    e.engine.enqueue(vec![b], TaskSource::User, ArchiveMode::Test);
    let (s, _) = wait(&e, |_, _| {});
    assert_eq!(s.success, 2, "两批都应处理");
}

#[test]
fn stop_now() {
    let c = Ctx::new("stopnow");
    let big = c.write("src/huge.bin", &random_bytes(40_000_000, 4));
    let archive = make(&c.out("huge.7z"), &[&big], None, &["-mx0"]);
    fs::remove_file(&big).unwrap();
    let e = env(&c, |_| {});
    e.engine.enqueue(vec![archive.clone()], TaskSource::User, ArchiveMode::Extract);
    let (s, items) = wait(&e, |ev, engine| {
        if matches!(ev, Event::Step(s) if s == "解压") {
            engine.stop_now();
        }
    });
    assert!(s.stopped);
    assert_eq!(items[0].result.kind, ResultKind::UserStopped);
    c.no_temp_left();
    assert!(s.remaining.contains(&archive), "被打断的文件应能继续");
    assert!(archive.is_file(), "停止时压缩包保持不动");
}

#[test]
fn stop_after_current_keeps_remaining() {
    let c = Ctx::new("stopafter");
    let a = c.copy_asset("测试模式 将密码写入文件名（无密码）.zip", Some("a"));
    let b = c.copy_asset("解压删除原文件测试.zip", Some("b"));
    let e = env(&c, |_| {});
    e.engine.enqueue(vec![a, b.clone()], TaskSource::User, ArchiveMode::Test);
    let (s, _) = wait(&e, |ev, engine| {
        if matches!(ev, Event::ItemStarted { index: 1, .. }) {
            engine.stop_after_current();
        }
    });
    assert!(s.stopped);
    assert_eq!(s.success, 1, "当前文件应处理完");
    assert_eq!(s.remaining, vec![b]);
}

// ---------- 监视文件夹、单实例 ----------

#[test]
fn watcher_with_subfolders() {
    let c = Ctx::new("watch");
    let watch = c.out("watch");
    let deep = watch.join("二级").join("三级");
    fs::create_dir_all(&deep).unwrap();
    let e = env(&c, |_| {});
    let _w = FolderWatcher::start(&[watch.clone()], e.engine.clone(), Duration::from_millis(200), 1, |m| panic!("{m}")).unwrap();
    fs::copy(repo().join("test-assets").join("解压删除原文件测试.zip"), watch.join("w.zip")).unwrap();
    let (s, _) = wait(&e, |_, _| {});
    assert_eq!(s.success, 1);
    assert!(watch.join("w").join("新建文本文档.txt").is_file(), "应自动解压");
    fs::copy(repo().join("test-assets").join("解压删除原文件测试.zip"), deep.join("w.zip")).unwrap();
    let (s, _) = wait(&e, |_, _| {});
    assert_eq!(s.success, 1);
    assert!(deep.join("w").join("新建文本文档.txt").is_file(), "三级子文件夹里的压缩包应自动解压");
    // 解压产生的新文件不应再次触发处理
    std::thread::sleep(Duration::from_millis(1500));
    assert_eq!(e.history.recent().len(), 2, "不应重复处理");
    let _ = &e.settings;
}

/// 多个文件夹、整个文件夹移进来、添加时已有的压缩包。
#[test]
fn watcher_folders_moved_in_and_existing() {
    let c = Ctx::new("watch-dirs");
    let zip = repo().join("test-assets").join("解压删除原文件测试.zip");
    let put = |dir: PathBuf| {
        fs::create_dir_all(&dir).unwrap();
        fs::copy(&zip, dir.join("w.zip")).unwrap();
        dir.join("w").join("新建文本文档.txt")
    };
    let (one, two) = (c.out("one"), c.out("two"));
    fs::create_dir_all(&one).unwrap();
    let old = put(two.join("原有").join("里层"));
    let e = env(&c, |_| {});
    let start = |folders: &[PathBuf]| FolderWatcher::start(folders, e.engine.clone(), Duration::from_millis(200), 1, |m| panic!("{m}")).unwrap();
    let w = start(&[one.clone(), two.clone()]);

    // 只是开始监视，不处理原来就有的
    std::thread::sleep(Duration::from_millis(1500));
    assert!(e.history.recent().is_empty(), "没有 scan 时不应处理已有的压缩包");

    // 在别处准备好两层文件夹，整个移进第一个文件夹
    let outside = c.out("outside");
    put(outside.join("甲"));
    put(outside.join("甲").join("乙"));
    fs::rename(outside.join("甲"), one.join("甲")).unwrap();
    let (s, _) = wait(&e, |_, _| {});
    assert_eq!(s.success, 2, "移进来的文件夹里两个压缩包都应解压");
    assert!(one.join("甲").join("w").join("新建文本文档.txt").is_file());
    assert!(one.join("甲").join("乙").join("w").join("新建文本文档.txt").is_file());

    // 刚要求处理已有的，就因为改动列表换了监视器：没处理完的交给新的，不会漏
    w.scan(&[two.clone(), outside.clone()]);
    let unfinished = w.take_unfinished();
    // 里面可能还有刚解压出的文件夹，下一轮会认出是自己解压的并跳过
    assert!(unfinished.contains(&two), "没处理完的应能取出：{unfinished:?}");
    assert!(!unfinished.iter().any(|p| p.starts_with(&outside)), "不在监视范围内的不处理：{unfinished:?}");
    drop(w);
    let w = start(&[one.clone(), two.clone()]);
    w.scan(&unfinished);
    let (s, _) = wait(&e, |_, _| {});
    assert_eq!(s.success, 1);
    assert!(old.is_file(), "子文件夹里已有的压缩包应解压");

    std::thread::sleep(Duration::from_millis(1500));
    assert_eq!(e.history.recent().len(), 3, "不应重复处理");
}

/// 分卷一卷一卷到：没齐时不处理，齐了只处理一次。写完到开始处理约 1 秒。
#[test]
fn watcher_waits_for_volumes() {
    let c = Ctx::new("watch-volumes");
    let big = c.write("src/big.bin", &random_bytes(300_000, 1));
    fs::create_dir_all(c.out("made")).unwrap();
    make(&c.out("made/v.7z"), &[&big], None, &["-mx0", "-v100k"]);
    // 不是 7z 开头记着总长度的情况：zip 靠末尾的目录判断
    make(&c.out("made/w.zip"), &[&big], None, &["-tzip", "-mx0", "-v100k"]);
    let watch = c.out("watch");
    fs::create_dir_all(&watch).unwrap();
    let e = env(&c, |_| {});
    // 与程序实际使用的间隔相同
    let _w = FolderWatcher::start(&[watch.clone()], e.engine.clone(), Duration::from_millis(300), 3, |m| panic!("{m}")).unwrap();
    for prefix in ["v.7z.", "w.zip."] {
        let vols = volumes_of(&c.out("made"), prefix);
        assert!(vols.len() >= 3);
        let copy = |p: &PathBuf| fs::copy(p, watch.join(p.file_name().unwrap())).unwrap();
        // 最后一卷先到，中间的最后到
        copy(vols.last().unwrap());
        vols.iter().take(vols.len() - 2).for_each(|p| { copy(p); });
        std::thread::sleep(Duration::from_millis(3000));
        assert!(!e.engine.is_busy() && e.rx.try_recv().is_err(), "{prefix} 没齐时不应处理");
        copy(&vols[vols.len() - 2]);
        let t = Instant::now();
        let (s, items) = wait(&e, |ev, _| {
            if matches!(ev, Event::ItemStarted { .. }) {
                println!("PERF {prefix} 最后写完到开始处理 {} ms", t.elapsed().as_millis());
            }
        });
        assert_eq!((s.success, items.len()), (1, 1), "{prefix} {:?}", items.iter().map(|i| &i.result).collect::<Vec<_>>());
        assert_eq!(items[0].members.len(), vols.len());
    }
    std::thread::sleep(Duration::from_millis(2000));
    assert_eq!(e.history.recent().len(), 2, "不应重复处理");
}

fn sz_with(zip_threads: usize, closers: usize, tar_stream: bool) -> SevenZip {
    let mut z = sz();
    z.tuning = bu_core::sevenzip::Tuning { zip_threads: Some(zip_threads), closers, tar_stream };
    z
}

fn extract_by(z: &SevenZip, file: &Path, password: &str, out: &Path) -> (bu_core::models::ArchiveResult, Vec<String>) {
    let (r, nested) = z.extract(&[file.to_path_buf()], password, out, &["*.skip".into()], None, Arc::new(AtomicBool::new(false)), Arc::new(NoSink));
    let mut nested: Vec<String> = nested.iter().map(|p| p.strip_prefix(out).unwrap().to_string_lossy().to_string()).collect();
    nested.sort();
    (r, nested)
}

/// 几个线程一起解压 zip、另开线程关闭文件，结果应与单线程完全一样。
#[test]
fn parallel_zip_matches_single() {
    let c = Ctx::new("parallel");
    let x = c.write("x.txt", b"x");
    for i in 0..300 {
        c.write(&format!("tree/d{}/子{}/f{i}.txt", i % 7, i % 3), format!("内容 {i}").as_bytes());
    }
    for i in 0..5u64 {
        c.write(&format!("tree/big{i}.bin"), &random_bytes(3_000_000 + i as usize, i + 1).iter().map(|b| b & 0x3F).collect::<Vec<_>>());
    }
    c.write("tree/a.skip", b"skip");
    fs::create_dir_all(c.out("tree/空目录")).unwrap();
    make(&c.out("tree/d1/inner.zip"), &[&x], None, &["-tzip"]);
    make(&c.out("tree/inner2.7z"), &[&x], None, &[]);
    let old = std::time::UNIX_EPOCH + Duration::from_secs(1_577_934_246);
    fs::File::options().write(true).open(c.out("tree/big1.bin")).unwrap().set_modified(old).unwrap();
    let plain = make(&c.out("plain.zip"), &[&c.out("tree")], None, &["-tzip", "-mx1"]);
    let aes = make(&c.out("aes.zip"), &[&c.out("tree")], Some("pw"), &["-tzip", "-mx1", "-mem=AES256"]);
    for (name, file, password) in [("plain", &plain, FAKE_PASSWORD), ("aes", &aes, "pw")] {
        let (one, many) = (c.out(&format!("{name}-1")), c.out(&format!("{name}-4")));
        let (r1, n1) = extract_by(&sz_with(1, 0, true), file, password, &one);
        let (r4, n4) = extract_by(&sz_with(4, 4, true), file, password, &many);
        assert!(r1.is_success() && r4.is_success(), "{name} {r1:?} {r4:?}");
        assert_eq!(listing(&one), listing(&many), "{name} 解出的内容");
        assert_eq!(n1, n4, "{name} 认出的压缩包");
        assert_eq!(n4.len(), 2);
        assert!(!many.join("tree/a.skip").exists());
    }
    // 密码不对、数据损坏、中途停止
    let (r, _) = extract_by(&sz_with(4, 4, true), &aes, "wrong", &c.out("wrong"));
    assert_eq!(r.kind, ResultKind::WrongPassword);
    let mut data = fs::read(&plain).unwrap();
    let middle = data.len() / 2;
    data[middle..middle + 64].iter_mut().for_each(|b| *b ^= 0x55);
    let bad = c.write("bad.zip", &data);
    let (r, _) = extract_by(&sz_with(4, 4, true), &bad, FAKE_PASSWORD, &c.out("bad"));
    assert_eq!(r.kind, ResultKind::UnknownError, "{r:?}");
    let stop = Arc::new(AtomicBool::new(true));
    let (r, _) = sz_with(4, 4, true).extract(&[plain], FAKE_PASSWORD, &c.out("stopped"), &[], None, stop, Arc::new(NoSink));
    assert_eq!(r.kind, ResultKind::UserStopped);
}

/// tar.gz 一步解压，结果应与先解出 tar 再解压完全一样；不能一步解压的退回两步。
#[test]
fn tar_stream_matches_two_steps() {
    let c = Ctx::new("tarstream");
    let x = c.write("x.txt", b"x");
    for i in 0..100 {
        c.write(&format!("tree/d{}/文件{i}.txt", i % 5), format!("内容 {i}").as_bytes());
    }
    c.write("tree/big.bin", &random_bytes(5_000_000, 3));
    c.write("tree/a.skip", b"skip");
    fs::create_dir_all(c.out("tree/空目录")).unwrap();
    make(&c.out("tree/inner.zip"), &[&x], None, &["-tzip"]);
    let tar = make(&c.out("t.tar"), &[&c.out("tree")], None, &["-ttar"]);
    let stop = || Arc::new(AtomicBool::new(false));
    let rules = vec!["*.skip".to_string()];
    let (r, _) = extract_by(&sz(), &tar, FAKE_PASSWORD, &c.out("two"));
    assert!(r.is_success());
    for (ext, kind) in [("tar.gz", "-tgzip"), ("tar.xz", "-txz"), ("tar.bz2", "-tbzip2")] {
        let file = make(&c.out(&format!("t.{ext}")), &[&tar], None, &[kind, "-mx1"]);
        let out = c.out(&format!("one-{ext}"));
        let (r, nested) = sz().extract_tar_stream(&file, &out, &rules, stop(), Arc::new(NoSink)).expect("应能一步解压");
        assert!(r.is_success(), "{ext} {r:?}");
        assert_eq!(listing(&c.out("two")), listing(&out), "{ext}");
        assert_eq!(nested, vec![out.join("tree").join("inner.zip")]);
    }
    // 里面不是 tar，或文件不完整：退回原来的方式，由它给出结果
    let fake = make(&c.out("假的.tar.gz"), &[&x], None, &["-tgzip"]);
    assert!(sz().extract_tar_stream(&fake, &c.out("fake"), &[], stop(), Arc::new(NoSink)).is_none());
    let data = fs::read(c.out("t.tar.gz")).unwrap();
    let cut = c.write("in/cut.tar.gz", &data[..data.len() / 2]);
    assert!(sz().extract_tar_stream(&cut, &c.out("cut"), &[], stop(), Arc::new(NoSink)).is_none());
    let e = env(&c, |_| {});
    let (_, items) = run(&e, &[cut.clone()], ArchiveMode::Extract);
    assert!(!items[0].result.is_success(), "{:?}", items[0].result);
    assert!(cut.is_file() && !c.out("in/cut").exists(), "不完整的不应留下解了一半的内容");
    // 完整流程：只算一个压缩包，解到同名文件夹
    fs::copy(c.out("t.tar.gz"), c.out("in/t.tar.gz")).unwrap();
    let (s, items) = run(&e, &[c.out("in/t.tar.gz")], ArchiveMode::Extract);
    assert!(items.iter().all(|i| i.result.is_success()), "{:?}", items.iter().map(|i| &i.result).collect::<Vec<_>>());
    assert_eq!(s.success, 2, "tar.gz 和里面的 inner.zip");
    assert!(c.out("in/t/big.bin").is_file() && c.out("in/t/inner/x.txt").is_file());
    assert!(items[0].source_recycled);
}

/// 测速：同一台机器上开关各项优化，交替跑几次取中位数。
#[test]
fn perf_extract_options() {
    let c = Ctx::new("perfopt");
    let median = |mut v: Vec<u128>| { v.sort(); v[v.len() / 2] };
    let compare = |name: &str, options: &[(&str, usize, usize)], file: &Path| {
        let mut times = vec![Vec::new(); options.len()];
        for round in 0..3 {
            for (i, (_, threads, closers)) in options.iter().enumerate() {
                let out = c.out(&format!("o-{round}-{i}"));
                let t = Instant::now();
                let (r, _) = extract_by(&sz_with(*threads, *closers, true), file, FAKE_PASSWORD, &out);
                times[i].push(t.elapsed().as_millis());
                assert!(r.is_success(), "{r:?}");
                fs::remove_dir_all(&out).unwrap();
            }
        }
        let text: Vec<String> = options.iter().zip(times).map(|(o, t)| format!("{} {} ms", o.0, median(t))).collect();
        println!("PERF {name}：{}", text.join("，"));
    };
    println!("PERF 处理器 {} 核，硬盘 {:?}", std::thread::available_parallelism().unwrap(), bu_core::disk::disk_of(&c.work));
    for i in 0..8u64 {
        c.write(&format!("large/{i}.bin"), &random_bytes(20 << 20, i + 1).iter().map(|b| b & 0x3F).collect::<Vec<_>>());
    }
    let large = make(&c.out("large.zip"), &[&c.out("large")], None, &["-tzip", "-mx1"]);
    compare("zip 8 个 20 MB 文件", &[("单线程", 1, 0), ("2 线程", 2, 0), ("4 线程", 4, 0)], &large);
    for i in 0..5000 {
        c.write(&format!("small/d{}/f{i}.dat", i % 50), &random_bytes(4000, i + 1));
    }
    let small = make(&c.out("small.zip"), &[&c.out("small")], None, &["-tzip", "-mx1"]);
    compare("zip 5000 个小文件", &[("原来", 1, 0), ("收尾 2 线程", 1, 2), ("收尾 4 线程", 1, 4), ("解压 4 线程", 4, 0), ("都开", 4, 4)], &small);
    let seven = make(&c.out("small.7z"), &[&c.out("small")], None, &["-mx1"]);
    compare("7z 5000 个小文件", &[("原来", 1, 0), ("收尾 2 线程", 1, 2), ("收尾 4 线程", 1, 4)], &seven);

    let tar = make(&c.out("large.tar"), &[&c.out("large")], None, &["-ttar"]);
    let gz = make(&c.out("large.tar.gz"), &[&tar], None, &["-tgzip", "-mx1"]);
    let mut times = [Vec::new(), Vec::new()];
    for round in 0..3 {
        for (i, list) in times.iter_mut().enumerate() {
            let (mid, out) = (c.out(&format!("m-{round}-{i}")), c.out(&format!("t-{round}-{i}")));
            let t = Instant::now();
            if i == 0 {
                assert!(extract_by(&sz(), &gz, FAKE_PASSWORD, &mid).0.is_success());
                assert!(extract_by(&sz(), &mid.join("large.tar"), FAKE_PASSWORD, &out).0.is_success());
            } else {
                let r = sz().extract_tar_stream(&gz, &out, &[], Arc::new(AtomicBool::new(false)), Arc::new(NoSink)).unwrap();
                assert!(r.0.is_success());
            }
            list.push(t.elapsed().as_millis());
            let _ = fs::remove_dir_all(&mid);
            fs::remove_dir_all(&out).unwrap();
        }
    }
    let [two, one] = times.map(median);
    println!("PERF tar.gz 160 MB：两步 {two} ms，一步 {one} ms");
}

/// 处理大压缩包时，硬盘允许就同时处理小的；同一批里小的排在前面。
#[test]
fn small_archives_do_not_wait_for_large() {
    let c = Ctx::new("lanes");
    println!("PERF 测试机的硬盘：{:?}", bu_core::disk::disk_of(&c.work));
    assert!(bu_core::disk::disk_of(&c.work).is_some());
    assert!(bu_core::disk::free_space(&c.work).unwrap() > 0);
    let data: Vec<u8> = random_bytes(30 << 20, 11).iter().map(|b| b & 0x3F).collect();
    let big = c.write("src/big.bin", &data);
    let small = c.write("src/small.txt", b"small");
    // PPMd 解压慢，有足够的时间看出先后
    let big = make(&c.out("big.7z"), &[&big], None, &["-m0=PPMd"]);
    let small = make(&c.out("small.7z"), &[&small], None, &[]);
    let nested = make(&c.out("nested.zip"), &[&small], None, &["-tzip"]);
    let names = |items: &[ArchiveItem]| items.iter().map(|i| i.file_path.file_name().unwrap().to_string_lossy().to_string()).collect::<Vec<_>>();
    let case = |name: &str, together: bool, one_batch: bool| {
        let dir = c.out(name);
        fs::create_dir_all(&dir).unwrap();
        let files: Vec<PathBuf> = [&big, &small, &nested].iter().map(|f| { let to = dir.join(f.file_name().unwrap()); fs::copy(f, &to).unwrap(); to }).collect();
        let e = env(&c, |_| {});
        e.engine.set_parallel_rule(10 << 20, move |_, _| together);
        if one_batch {
            e.engine.enqueue(files.clone(), TaskSource::User, ArchiveMode::Extract);
        } else {
            files.iter().for_each(|f| e.engine.enqueue(vec![f.clone()], TaskSource::Watch, ArchiveMode::Extract));
        }
        let (s, items) = wait(&e, |_, _| {});
        assert!(items.iter().all(|i| i.result.is_success()), "{:?}", items.iter().map(|i| (&i.file_path, &i.result)).collect::<Vec<_>>());
        assert_eq!(s.success, 4, "全部处理完才算一轮结束");
        assert!(dir.join("nested/small.txt").is_file() && dir.join("big/big.bin").is_file());
        assert!(e.rx.recv_timeout(Duration::from_millis(300)).is_err(), "结束后不应再有事件");
        names(&items)
    };
    assert_eq!(case("ssd", true, false).last().unwrap(), "big.7z", "能同时处理时，小的（包括里面套的）先完成");
    assert_eq!(case("hdd", false, false)[0], "big.7z", "不能同时处理时按顺序来");
    let order = case("batch", false, true);
    assert_eq!(order[..2], ["small.7z", "nested.zip"], "同一批里小的排在前面");
    c.no_temp_left();
}

/// 空间不够时一开始就失败，不写文件，压缩包保留。
#[test]
fn not_enough_space() {
    let c = Ctx::new("space");
    let files: Vec<PathBuf> = (0..500).map(|i| c.write(&format!("src/{i}.bin"), b"x")).collect();
    let zip = make(&c.out("huge.zip"), &[files[0].parent().unwrap()], None, &["-tzip", "-mx0"]);
    // 把目录里每个文件的解压后大小改成约 4 GB，合计约 2 TB
    let mut data = fs::read(&zip).unwrap();
    let mut patched = 0;
    for i in 0..data.len() - 46 {
        if data[i..].starts_with(b"PK\x01\x02") && data[i + 24..i + 28] == [1, 0, 0, 0] {
            data[i + 24..i + 28].copy_from_slice(&0xFFFF_FFF0u32.to_le_bytes());
            patched += 1;
        }
    }
    assert_eq!(patched, 500);
    fs::write(&zip, data).unwrap();
    let e = env(&c, |_| {});
    let (_, items) = run(&e, &[zip.clone()], ArchiveMode::Extract);
    assert_eq!(items[0].result.kind, ResultKind::NotEnoughSpace, "{:?}", items[0].result);
    println!("{} {}", items[0].result.text(), items[0].detail_text());
    assert!(zip.is_file() && !c.out("huge").exists());
    c.no_temp_left();
}

/// 失败后加了新密码再试：只试新密码；要求重新解压时从头试。
#[test]
fn retry_tries_only_new_passwords() {
    let c = Ctx::new("retry");
    let x = c.write("src/x.txt", b"x");
    let file = make(&c.out("r.zip"), &[&x], Some("right"), &["-tzip", "-mem=AES256"]);
    let e = env(&c, |_| {});
    e.passwords.add(&wrong("w", 50));
    let totals = |file: &PathBuf| {
        let mut max = 0;
        e.engine.enqueue(vec![file.clone()], TaskSource::User, ArchiveMode::Extract);
        let (_, items) = wait(&e, |ev, _| {
            if let Event::PasswordProgress { total, .. } = ev {
                max = max.max(*total);
            }
        });
        (max, items[0].result.kind)
    };
    assert_eq!(totals(&file), (50, ResultKind::WrongPassword));
    e.passwords.add(&["w-new".into()]);
    assert_eq!(totals(&file), (1, ResultKind::WrongPassword), "只试新加的");
    assert_eq!(totals(&file), (0, ResultKind::WrongPassword), "没有新密码时直接失败");
    e.engine.forget_tried(&file);
    assert_eq!(totals(&file), (51, ResultKind::WrongPassword), "从头试");
    e.passwords.add(&["right".into()]);
    assert_eq!(totals(&file), (1, ResultKind::Success));
}

#[test]
fn single_instance_forwards() {
    let name = format!("BetterUnzipTest{}", std::process::id());
    let (tx, rx) = channel();
    let first = SingleInstance::try_start(&name, &[], move |a| {
        let _ = tx.send(a);
    });
    assert!(first.is_some(), "第一个实例应成功");
    let args = vec![PathBuf::from("/x/a.7z"), PathBuf::from("/x/b 1.zip")];
    let second = std::thread::spawn({
        let name = name.clone();
        let args = args.clone();
        move || SingleInstance::try_start(&name, &args, |_| {}).is_none()
    })
    .join()
    .unwrap();
    assert!(second, "第二个实例应转发后退出");
    let got = rx.recv_timeout(Duration::from_secs(10)).unwrap();
    assert_eq!(got, args);
}

/// zip 传统加密的预检：正确密码一定通过，大的“仅存储”文件也很快找到。
#[test]
fn zipcrypto_precheck() {
    let c = Ctx::new("zipcrypto");
    let big = c.write("src/big.bin", &random_bytes(30 << 20, 7));
    let small = c.write("src/small.txt", b"small");
    let cases = [
        ("仅存储大文件", make(&c.out("z1.zip"), &[&big], Some("zpw1"), &["-tzip", "-mem=ZipCrypto", "-mx0"]), "zpw1"),
        ("压缩", make(&c.out("z2.zip"), &[&small, &big], Some("zpw2"), &["-tzip", "-mem=ZipCrypto"]), "zpw2"),
        // 7z.exe 不允许 ZipCrypto 用非 ASCII 密码；非 ASCII 密码不做预检，单元测试里已覆盖
        ("特殊字符密码", make(&c.out("z3.zip"), &[&small], Some("p@ss word!#3"), &["-tzip", "-mem=ZipCrypto"]), "p@ss word!#3"),
        ("AES", make(&c.out("z4.zip"), &[&small], Some("zpw4"), &["-tzip", "-mem=AES256"]), "zpw4"),
    ];
    for (name, path, password) in cases {
        let mut list = wrong("w", 3000);
        list.insert(2500, password.to_string());
        let t = Instant::now();
        let r = find(&path, &list);
        println!("PERF zip {name}：3000 个密码 {} ms", t.elapsed().as_millis());
        assert!(r.is_success(), "{name}：{r:?}");
        assert_eq!(r.password.as_deref(), Some(password), "{name}");
        assert_eq!(find(&path, &wrong("w", 500)).kind, ResultKind::WrongPassword, "{name}");
    }
}

/// 跳过规则也用于文件夹里的压缩包；直接拖入的照常处理。
#[test]
fn skip_rules_block_archives() {
    let c = Ctx::new("block");
    let src = c.write("src/a.txt", b"a");
    fs::create_dir_all(c.out("in")).unwrap();
    let ad = make(&c.out("in/营销.zip"), &[&src], None, &["-tzip"]);
    make(&c.out("in/资源.zip"), &[&src], None, &["-tzip"]);
    let e = env(&c, |s| {
        s.filter_enabled = true;
        s.filter_rules = vec!["营销.zip".into()];
    });
    let (_, items) = run(&e, &[c.out("in")], ArchiveMode::Test);
    let names: Vec<String> = items.iter().map(|i| i.file_path.file_name().unwrap().to_string_lossy().to_string()).collect();
    assert_eq!(names, vec!["资源.zip".to_string()]);
    let (_, items) = run(&e, &[ad], ArchiveMode::Test);
    assert_eq!(items.len(), 1, "直接拖入的压缩包照常处理");
}

/// 大的 ZipCrypto zip 先拿第一个通过预检的密码直接解压；猜错了再照常找，结果不变。
#[test]
fn zipcrypto_direct_extract() {
    use bu_core::models::ArchiveRole;
    use bu_core::processor;
    use bu_core::zipcheck::ZipCryptoProbe;
    let c = Ctx::new("zipdirect");
    // 比“只试开头”的长度大，这样碰巧通过预检的错误密码才会真的拿去解压
    let content = random_bytes(40 << 20, 11);
    let big = c.write("src/big.bin", &content);
    let zip = make(&c.out("in/big.zip"), &[&big], Some("right1"), &["-tzip", "-mem=ZipCrypto", "-mx0"]);
    let probe = ZipCryptoProbe::read(&mut fs::File::open(&zip).unwrap(), 0, Some(content.len() as u64)).expect("应能读出加密头");
    // 找一个能通过预检、但不对的密码，排在正确密码前面
    let decoy = (0..100_000).map(|i| format!("d{i}")).find(|w| probe.may_match(w)).expect("应有通过预检的错误密码");
    let item = ArchiveItem::new(zip.clone(), ArchiveRole::Normal, vec![zip.clone()]);
    let s = AppSettings::default();
    let stop = Arc::new(AtomicBool::new(false));
    let sink: Arc<dyn Sink> = Arc::new(NoSink);
    let sz = sz();
    assert_eq!(sz.quick_candidate(&[zip.clone()], &["x".into(), decoy.clone(), "right1".into()], 1, &stop, sink.as_ref()).as_deref(), Some(decoy.as_str()));
    assert_eq!(sz.quick_candidate(&[zip.clone()], &["right1".into()], u64::MAX, &stop, sink.as_ref()), None, "小于门槛不直接解压");
    for (name, list) in [("先猜错", vec![decoy.clone(), "w".into(), "right1".into()]), ("直接猜对", vec!["right1".into(), decoy.clone()])] {
        let t = Instant::now();
        let p = processor::process_with(&sz, &item, &list, &s, ArchiveMode::Extract, &stop, &sink, 1);
        println!("PERF zip 直接解压 {name}：{} ms", t.elapsed().as_millis());
        assert!(p.result.is_success(), "{name}：{:?}", p.result);
        assert_eq!(p.result.password.as_deref(), Some("right1"), "{name}");
        let main = p.main.unwrap();
        let out = bu_core::fileops::walk_files(&main);
        assert_eq!(out.len(), 1, "{name}");
        assert_eq!(fs::read(&out[0]).unwrap(), content, "{name}");
        fs::remove_dir_all(&main).unwrap();
    }
    let p = processor::process_with(&sz, &item, &[decoy.clone(), "w".into()], &s, ArchiveMode::Extract, &stop, &sink, 1);
    assert_eq!(p.result.kind, ResultKind::WrongPassword);
    c.no_temp_left();
}

/// 大文件只试解开头就能选出密码，不用整读一遍，不限于 ZipCrypto 的 zip。
#[test]
fn large_archives_quick_test() {
    use bu_core::models::ArchiveRole;
    use bu_core::processor;
    let c = Ctx::new("quicktest");
    // 只用 64 种字节：能压缩到约 75%。纯随机数据压不动，7-Zip 会改成仅存储，就测不到“压缩”的情况
    let content: Vec<u8> = random_bytes(64 << 20, 23).iter().map(|b| b & 0x3F).collect();
    let big = c.write("src/big.bin", &content);
    let stop = Arc::new(AtomicBool::new(false));
    let sink: Arc<dyn Sink> = Arc::new(NoSink);
    let sz = sz();
    let cases = [
        ("zip AES 仅存储", "a.zip", vec!["-tzip", "-mem=AES256", "-mx0"], true),
        ("zip AES 压缩", "b.zip", vec!["-tzip", "-mem=AES256", "-mx1"], true),
        ("zip ZipCrypto 压缩", "c.zip", vec!["-tzip", "-mem=ZipCrypto", "-mx1"], true),
        ("7z 压缩", "d.7z", vec!["-t7z", "-mx1"], true),
        // 仅存储的加密 7z 没有密码校验，试开头分辨不出来，应退回完整验证
        ("7z 仅存储", "e.7z", vec!["-t7z", "-mx0"], false),
    ];
    for (name, file, opts, quick) in cases {
        let path = make(&c.out(&format!("in/{file}")), &[&big], Some("right2"), &opts);
        let stored = opts.contains(&"-mx0");
        assert_eq!(fs::metadata(&path).unwrap().len() < content.len() as u64, !stored, "{name}：压缩方式和预期不符");
        // AES 的 zip 仅存储时只靠 2 字节校验，错误密码有 1/65536 会碰巧通过，少放几个避免测试偶发失败
        let wrongs = wrong("w", if stored { 10 } else { 300 });
        let mut list = wrongs.clone();
        list.push("right2".into());
        let t = Instant::now();
        let got = sz.quick_candidate(&[path.clone()], &list, 1, &stop, sink.as_ref());
        let quick_ms = t.elapsed().as_millis();
        assert_eq!(got.as_deref(), quick.then_some("right2"), "{name}");
        assert_eq!(sz.quick_candidate(&[path.clone()], &wrongs, 1, &stop, sink.as_ref()), None, "{name}：没有正确密码");
        let t = Instant::now();
        assert_eq!(find(&path, &list).password.as_deref(), Some("right2"), "{name}");
        println!("PERF {name} 64 MB：只试开头 {quick_ms} ms，完整验证 {} ms", t.elapsed().as_millis());

        let item = ArchiveItem::new(path.clone(), ArchiveRole::Normal, vec![path.clone()]);
        let p = processor::process_with(&sz, &item, &list, &AppSettings::default(), ArchiveMode::Extract, &stop, &sink, 1);
        assert_eq!(p.result.password.as_deref(), Some("right2"), "{name}：{:?}", p.result);
        let main = p.main.unwrap();
        let out = bu_core::fileops::walk_files(&main);
        assert_eq!(out.len(), 1, "{name}");
        assert!(fs::read(&out[0]).unwrap() == content, "{name}：内容不对");
        fs::remove_dir_all(&main).unwrap();

        if quick {
            // 改坏后半部分：完整验证会失败，只试开头仍能选出密码，说明没有整读
            let mut data = fs::read(&path).unwrap();
            let at = data.len() * 3 / 4;
            data[at..at + 64].iter_mut().for_each(|b| *b ^= 0x5A);
            fs::write(&path, &data).unwrap();
            assert_eq!(sz.quick_candidate(&[path.clone()], &list, 1, &stop, sink.as_ref()).as_deref(), Some("right2"), "{name}：不应读到后半部分");
            let p = processor::process_with(&sz, &item, &list, &AppSettings::default(), ArchiveMode::Extract, &stop, &sink, 1);
            assert!(!p.result.is_success(), "{name}：损坏的文件不能算成功");
        }
    }
    let left = fs::read_dir(c.out("in")).unwrap().flatten().any(|e| e.file_name().to_string_lossy().starts_with(TEMP_FOLDER_PREFIX));
    assert!(!left, "临时文件夹应删除");
}

/// 视频后面拼着压缩包：视频比 7-Zip 查找的范围（8 MB）长时也能解压，不管扩展名有没有改过。
#[test]
fn archive_after_video() {
    let c = Ctx::new("video");
    let text = c.write("src/说明.txt", "内容".as_bytes());
    let data = c.write("src/data.bin", &random_bytes(300_000, 3));
    let video = fake_mp4(9 << 20);
    let inputs: &[&Path] = &[&text, &data];
    let cases = [
        ("zip", make(&c.out("raw/a.zip"), inputs, None, &["-tzip"]), None),
        ("zip-ZipCrypto", make(&c.out("raw/b.zip"), inputs, Some("vpw"), &["-tzip", "-mem=ZipCrypto"]), Some("vpw")),
        ("zip-AES", make(&c.out("raw/c.zip"), inputs, Some("vpw"), &["-tzip", "-mem=AES256"]), Some("vpw")),
        ("7z", make(&c.out("raw/d.7z"), inputs, Some("vpw"), &[]), Some("vpw")),
        ("7z-文件名加密", make(&c.out("raw/e.7z"), inputs, Some("vpw"), &["-mhe=on"]), Some("vpw")),
    ];
    let e = env(&c, |_| {});
    e.passwords.add(&["w1", "w2", "vpw"].map(String::from));
    for (name, raw, password) in cases {
        let mut all = video.clone();
        all.extend(fs::read(&raw).unwrap());
        // 改成 .zip 的里面也可能是 7z，按内容识别
        for ext in ["mp4", "zip"] {
            let file = c.write(&format!("in/{name}-{ext}.{ext}"), &all);
            let (s, items) = run(&e, &[file.clone()], ArchiveMode::Extract);
            assert_eq!((s.success, s.total()), (1, 1), "{name}.{ext}：{:?}", items.iter().map(|i| i.result.clone()).collect::<Vec<_>>());
            if let Some(pw) = password {
                assert_eq!(items[0].result.password.as_deref(), Some(pw), "{name}.{ext}");
            }
            let out = c.out(&format!("in/{name}-{ext}"));
            assert_eq!(fs::read(out.join("data.bin")).unwrap(), fs::read(&data).unwrap(), "{name}.{ext}");
            assert_eq!(fs::read(out.join("说明.txt")).unwrap(), "内容".as_bytes(), "{name}.{ext}");
        }
    }
    let plain = c.write("in/普通.mp4", &video);
    assert!(!collector::is_archive(&plain), "普通视频不处理");
    assert!(plain.is_file());
}
