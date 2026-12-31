//! 处理结果、待处理的压缩包等基本类型。

use std::path::PathBuf;

use chrono::{DateTime, Local};
use serde::{Deserialize, Serialize};

pub const APP_NAME: &str = "BetterUnzip";

/// 虚拟密码，用于探测压缩包是否加密；与旧版保持一致。
pub const FAKE_PASSWORD: &str = "FAKEPASSWORD";

/// 临时解压文件夹的名称前缀，每个任务唯一。
pub const TEMP_FOLDER_PREFIX: &str = ".BetterUnzip-tmp-";

/// 处理模式：只找密码 / 解压。界面上只有解压，只找密码供内部和测试使用。
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize, Default)]
pub enum ArchiveMode {
    Test,
    #[default]
    Extract,
}

/// 处理结果类型。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ResultKind {
    Success,
    Skip,
    Warning,
    WrongPassword,
    MissingVolume,
    WrongFiletype,
    UnknownError,
    NotEnoughMemory,
    NotEnoughSpace,
    UserStopped,
}

/// 结果的总体状态，用于统计和筛选。
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub enum ResultState {
    Success,
    Fail,
    Skip,
}

/// 一次试密码、解压或一个文件的处理结果。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ArchiveResult {
    pub kind: ResultKind,
    pub password: Option<String>,
    pub detail: Option<String>,
}

impl ArchiveResult {
    pub fn success(password: Option<String>) -> Self {
        Self { kind: ResultKind::Success, password, detail: None }
    }

    pub fn skip(detail: Option<&str>) -> Self {
        Self { kind: ResultKind::Skip, password: None, detail: detail.map(str::to_string) }
    }

    pub fn fail(kind: ResultKind) -> Self {
        Self { kind, password: None, detail: None }
    }

    pub fn fail_with(kind: ResultKind, detail: impl Into<String>) -> Self {
        Self { kind, password: None, detail: Some(detail.into()) }
    }

    pub fn is_success(&self) -> bool {
        self.kind == ResultKind::Success
    }

    pub fn state(&self) -> ResultState {
        match self.kind {
            ResultKind::Success => ResultState::Success,
            ResultKind::Skip => ResultState::Skip,
            _ => ResultState::Fail,
        }
    }

    /// 界面显示的结果文本：说清楚发生了什么，不用 7-Zip 的术语。
    pub fn text(&self) -> String {
        match self.kind {
            ResultKind::Success => "成功".into(),
            ResultKind::Skip => match &self.detail {
                Some(d) if !d.is_empty() => format!("跳过：{d}"),
                _ => "跳过".into(),
            },
            ResultKind::Warning => "部分文件有问题".into(),
            ResultKind::WrongPassword => "需要密码".into(),
            ResultKind::MissingVolume => "缺少分卷".into(),
            ResultKind::WrongFiletype => "不是压缩包，或文件已损坏".into(),
            ResultKind::NotEnoughMemory => "内存或磁盘空间不足".into(),
            ResultKind::NotEnoughSpace => "磁盘空间不足".into(),
            ResultKind::UserStopped => "已停止".into(),
            ResultKind::UnknownError => "解压失败".into(),
        }
    }

    /// 用于显示的密码：没有密码时为空。
    pub fn password_text(&self) -> String {
        if self.kind != ResultKind::Success {
            return String::new();
        }
        match &self.password {
            Some(p) if p != FAKE_PASSWORD => p.clone(),
            _ => String::new(),
        }
    }
}

/// 压缩文件在分卷组中的角色。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ArchiveRole {
    Normal,
    VolumeFirst,
}

/// 一个待处理的压缩文件，分卷组只保留首个分卷。
#[derive(Clone, Debug)]
pub struct ArchiveItem {
    pub file_path: PathBuf,
    pub role: ArchiveRole,
    /// 同组的全部文件，首卷在前；普通压缩文件只有自身。
    pub members: Vec<PathBuf>,
    pub result: ArchiveResult,
    pub extract_path: Option<PathBuf>,
    pub finished_at: Option<DateTime<Local>>,
    /// 解压成功后压缩包已移到回收站。
    pub source_recycled: bool,
    /// 附加说明，例如压缩包为什么没有移到回收站。
    pub notes: Vec<String>,
    /// 从别的压缩包里解出来的。所在文件夹里只有它时，内容直接放进这个文件夹，不再多套一层。
    pub from_archive: bool,
}

impl ArchiveItem {
    pub fn new(file_path: PathBuf, role: ArchiveRole, members: Vec<PathBuf>) -> Self {
        let members = if members.is_empty() { vec![file_path.clone()] } else { members };
        Self {
            file_path,
            role,
            members,
            result: ArchiveResult::skip(None),
            extract_path: None,
            finished_at: None,
            source_recycled: false,
            notes: Vec::new(),
            from_archive: false,
        }
    }

    /// 结果说明：附加说明和结果详情，用“；”连起来。
    pub fn detail_text(&self) -> String {
        let mut parts: Vec<&str> = self.notes.iter().map(String::as_str).collect();
        if let Some(d) = &self.result.detail {
            parts.push(d);
        }
        parts.retain(|s| !s.is_empty());
        parts.join("；")
    }
}
