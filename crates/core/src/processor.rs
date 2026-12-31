//! 单个压缩文件的找密码与解压流程。

use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::Arc;

use crate::embedded;
use crate::fileops;
use crate::layout;
use crate::models::{ArchiveItem, ArchiveMode, ArchiveResult, ResultKind, FAKE_PASSWORD, TEMP_FOLDER_PREFIX};
use crate::naming::{self, Signature};
use crate::settings::AppSettings;
use crate::sevenzip::{SevenZip, Sink};
use crate::zipenc;

/// 处理一个压缩包的结果。
pub struct Processed {
    pub result: ArchiveResult,
    /// 解压到的同名文件夹。
    pub main: Option<PathBuf>,
    /// 解出的文件里本身是压缩包的那些（已经是移动后的路径），供递归解压直接使用。
    pub nested: Vec<PathBuf>,
}

impl Processed {
    fn only(result: ArchiveResult) -> Self {
        Self { result, main: None, nested: Vec::new() }
    }
}

/// zip 文件名编码总是自动识别；识别不出时交给 7-Zip 按系统默认处理。
pub fn resolve_code_page(file: &Path) -> Option<u32> {
    let looks_zip = file.extension().is_some_and(|e| e.eq_ignore_ascii_case("zip")) || naming::detect_file(file) == Signature::Zip
        || embedded::find_in_file(file).is_some_and(|e| e.kind == Signature::Zip);
    if looks_zip { zipenc::detect(file) } else { None }
}

fn temp_name() -> String {
    use std::time::{SystemTime, UNIX_EPOCH};
    let n = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0);
    let mix = (n as u64) ^ ((std::process::id() as u64) << 32) ^ (&n as *const _ as u64);
    format!("{TEMP_FOLDER_PREFIX}{:08x}", (mix.wrapping_mul(0x9E37_79B9_7F4A_7C15) >> 32) as u32)
}

/// 加密文件至少这么大时，每个密码只试解开头一小段，拿第一个没出错的直接解压：解压时的校验就验证了密码，
/// 省掉单独验证时把大文件整读一遍。猜错了再按原来的方式找密码。
pub const DIRECT_EXTRACT_MIN_SIZE: u64 = 200 << 20;

/// 找密码，解压时先放入唯一的临时文件夹，成功后再按整理方式移出。
pub fn process(
    sz: &SevenZip,
    item: &ArchiveItem,
    candidates: &[String],
    s: &AppSettings,
    mode: ArchiveMode,
    stop: &Arc<AtomicBool>,
    sink: &Arc<dyn Sink>,
) -> Processed {
    process_with(sz, item, candidates, s, mode, stop, sink, DIRECT_EXTRACT_MIN_SIZE)
}

/// 同 process，可以指定直接解压的大小门槛（测试用）。
#[allow(clippy::too_many_arguments)]
pub fn process_with(
    sz: &SevenZip,
    item: &ArchiveItem,
    candidates: &[String],
    s: &AppSettings,
    mode: ArchiveMode,
    stop: &Arc<AtomicBool>,
    sink: &Arc<dyn Sink>,
    direct_min_size: u64,
) -> Processed {
    let file = &item.file_path;
    if !file.is_file() {
        return Processed::only(ArchiveResult::skip(Some("文件不存在")));
    }
    sink.step("检查压缩包");
    let mut rest: Vec<String> = candidates.to_vec();
    if mode == ArchiveMode::Extract {
        if let Some(guess) = sz.quick_candidate(&item.members, candidates, direct_min_size, stop, sink.as_ref()) {
            let p = extract_and_place(sz, item, &guess, s, stop, sink, "解压（同时验证密码）");
            if p.result.kind != ResultKind::WrongPassword {
                return p;
            }
            // 猜错了：这个密码不再试，其余照常找
            rest.retain(|c| *c != guess);
            sink.step("检查压缩包");
        }
    }
    let found = sz.find_password(&item.members, &rest, stop, sink.as_ref());
    if !found.is_success() || mode == ArchiveMode::Test {
        return Processed::only(found);
    }
    let password = found.password.clone().unwrap_or_else(|| FAKE_PASSWORD.to_string());
    extract_and_place(sz, item, &password, s, stop, sink, "解压")
}

/// 用给定的密码解压到临时文件夹，成功后按整理方式移出。
#[allow(clippy::too_many_arguments)]
fn extract_and_place(
    sz: &SevenZip,
    item: &ArchiveItem,
    password: &str,
    s: &AppSettings,
    stop: &Arc<AtomicBool>,
    sink: &Arc<dyn Sink>,
    step: &str,
) -> Processed {
    let file = &item.file_path;
    let target_dir = file.parent().map(Path::to_path_buf).unwrap_or_default();
    let temp = target_dir.join(temp_name());
    sink.step(step);
    sink.extract_progress(0);
    let rules: Vec<String> = if s.filter_enabled { s.filter_rules.clone() } else { Vec::new() };
    let code_page = resolve_code_page(file);
    // tar.gz 这类反正要继续解压里面的 tar，直接一步解完
    let mut done = None;
    if s.extract_nested && item.members.len() == 1 {
        done = sz.extract_tar_stream(file, &temp, &rules, stop.clone(), sink.clone());
        if done.is_none() {
            let _ = fileops::delete_path(&temp);
        }
    }
    let (extract, nested_in_temp) =
        done.unwrap_or_else(|| sz.extract(&item.members, password, &temp, &rules, code_page, stop.clone(), sink.clone()));
    if !extract.is_success() {
        let _ = fileops::delete_path(&temp);
        return Processed::only(extract);
    }

    sink.extract_progress(100);
    let _ = std::fs::create_dir_all(&temp);
    sink.step("整理文件");
    let title = naming::get_title(&file.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default());
    // 从别的压缩包里解出来的，所在文件夹又只有它：它解压后会移走，再建同名文件夹就只剩一层空壳，所以直接放进所在文件夹。
    // 没有回收站时压缩包会留在原处，仍然分开放
    let merge = item.from_archive && layout::contains_only(&target_dir, &item.members) && fileops::has_recycle_bin(file);
    let dest = if merge { Ok(target_dir.clone()) } else { layout::new_dest(&target_dir, &title) };
    let placed = dest.and_then(|dest| {
        sink.output_dir(&dest);
        layout::place_in(&temp, &dest, s.layout, &nested_in_temp)
    });
    match placed {
        Ok((main, nested)) => {
            let _ = fileops::delete_path(&temp);
            Processed { result: ArchiveResult::success(Some(password.to_string())), main: Some(main), nested }
        }
        // 移动失败时保留临时文件夹，避免丢失已解压的内容
        Err(e) => Processed::only(ArchiveResult::fail_with(
            ResultKind::UnknownError,
            format!("整理文件失败：{e}，已解压的内容保留在 {}", temp.display()),
        )),
    }
}
